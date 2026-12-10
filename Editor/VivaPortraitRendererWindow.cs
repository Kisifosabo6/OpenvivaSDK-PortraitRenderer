using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;

/// <summary>
/// Renders a transparent-background portrait of a character inside an isolated PreviewScene,
/// matching the Scene View camera position/rotation with adjustable key & rim lighting.
/// </summary>
public class VivaPortraitRendererWindow : EditorWindow
{
    private const string PendingBatchKey = "VivaPortraitRenderer.PendingBatchFolder";
    private const string AutoExitPlayKey = "VivaPortraitRenderer.AutoExitPlay";

    [SerializeField] private GameObject sourceCharacter;
    [SerializeField] private int renderWidth = 1024;
    [SerializeField] private int renderHeight = 1024;
    [SerializeField] private bool liveSyncCamera = true;

    [SerializeField] private AnimationClip animClip;
    [SerializeField] private float animTime = 0f;
    [SerializeField] private float batchStartTime = 0f;
    [SerializeField] private float batchEndTime = 0f;
    [SerializeField] private int batchFps = 24;
    [SerializeField] private bool simulatePhysicsInPlayMode = true;

    [SerializeField] private float keyLightIntensity = 1.2f;
    [SerializeField] private Vector2 keyLightAngles = new Vector2(35f, -30f);
    [SerializeField] private float rimLightIntensity = 0.8f;
    [SerializeField] private Vector2 rimLightAngles = new Vector2(15f, 150f);

    [SerializeField] private Vector3 camPosition = new Vector3(0f, 1.35f, 1.8f);
    [SerializeField] private Quaternion camRotation = Quaternion.Euler(5f, 180f, 0f);
    [SerializeField] private float camFov = 35f;
    [SerializeField] private bool camOrthographic = false;
    [SerializeField] private float camOrthoSize = 1f;
    [SerializeField] private float camNearClip = 0.01f;
    [SerializeField] private float camFarClip = 1000f;

    private Scene previewScene;
    private bool hasPreviewScene;
    private GameObject previewClone;
    private Camera previewCam;
    private Light keyLight;
    private Light rimLight;
    private RenderTexture previewRt;

    private PlayableGraph animGraph;
    private AnimationClipPlayable animClipPlayable;
    private VivaPortraitCaptureRunner activeRunner;
    private bool isCapturingSequence;

    [MenuItem("Tools/Character Portrait Renderer")]
    public static void ShowWindow()
    {
        GetWindow<VivaPortraitRendererWindow>("Character Portrait Renderer");
    }

    private void OnEnable()
    {
        if (sourceCharacter == null && Selection.activeGameObject != null)
        {
            sourceCharacter = Selection.activeGameObject;
        }
        SceneView.duringSceneGui += OnSceneGUI;
        EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        SyncFromSceneViewCamera();

        if (Application.isPlaying)
        {
            TryStartPendingPlayModeBatch();
        }
    }

    private void OnDisable()
    {
        SceneView.duringSceneGui -= OnSceneGUI;
        EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
        StopActiveRunner();
        CleanupPreviewScene();
        ReleasePreviewRt();
    }

    private void OnPlayModeStateChanged(PlayModeStateChange state)
    {
        if (state == PlayModeStateChange.ExitingEditMode || state == PlayModeStateChange.ExitingPlayMode)
        {
            StopActiveRunner();
            CleanupPreviewScene();
        }
        else if (state == PlayModeStateChange.EnteredPlayMode)
        {
            TryStartPendingPlayModeBatch();
        }
    }

    private void OnSceneGUI(SceneView sv)
    {
        if (!liveSyncCamera || sv == null || sv.camera == null)
            return;

        Transform t = sv.camera.transform;
        if (t.position != camPosition || t.rotation != camRotation || !Mathf.Approximately(sv.camera.fieldOfView, camFov))
        {
            SyncFromSceneViewCamera(sv);
            Repaint();
        }
    }

    private void OnGUI()
    {
        GUILayout.Label("Character Portrait Renderer (Transparent PNG)", EditorStyles.boldLabel);

        EditorGUI.BeginChangeCheck();
        sourceCharacter = (GameObject)EditorGUILayout.ObjectField("Character", sourceCharacter, typeof(GameObject), true);
        if (EditorGUI.EndChangeCheck())
        {
            RebuildPreviewClone();
        }

        EditorGUILayout.BeginHorizontal();
        renderWidth = Mathf.Clamp(EditorGUILayout.IntField("Width", renderWidth), 64, 4096);
        renderHeight = Mathf.Clamp(EditorGUILayout.IntField("Height", renderHeight), 64, 4096);
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space();

        GUILayout.Label("Camera", EditorStyles.boldLabel);
        liveSyncCamera = EditorGUILayout.Toggle("Live Sync Scene Camera", liveSyncCamera);
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Sync from Scene View"))
        {
            SyncFromSceneViewCamera();
            Repaint();
        }
        if (GUILayout.Button("Refresh Pose / Clone"))
        {
            RebuildPreviewClone();
            Repaint();
        }
        EditorGUILayout.EndHorizontal();

        camFov = EditorGUILayout.Slider("Field of View", camFov, 10f, 90f);

        EditorGUILayout.Space();

        GUILayout.Label("Preview Lights", EditorStyles.boldLabel);
        keyLightIntensity = EditorGUILayout.Slider("Key Light Intensity", keyLightIntensity, 0f, 4f);
        keyLightAngles = EditorGUILayout.Vector2Field("Key Light Angles (Pitch, Yaw)", keyLightAngles);
        rimLightIntensity = EditorGUILayout.Slider("Rim Light Intensity", rimLightIntensity, 0f, 4f);
        rimLightAngles = EditorGUILayout.Vector2Field("Rim Light Angles (Pitch, Yaw)", rimLightAngles);

        EditorGUILayout.Space();

        GUILayout.Label("Animation Sequence", EditorStyles.boldLabel);
        EditorGUI.BeginChangeCheck();
        AnimationClip newClip = (AnimationClip)EditorGUILayout.ObjectField("Animation Clip", animClip, typeof(AnimationClip), false);
        if (EditorGUI.EndChangeCheck())
        {
            animClip = newClip;
            animTime = 0f;
            batchStartTime = 0f;
            batchEndTime = animClip != null ? animClip.length : 0f;
            RebuildAnimGraph();
            SampleAnimationIfPresent(animTime);
            Repaint();
        }

        if (animClip != null)
        {
            EditorGUI.BeginChangeCheck();
            animTime = EditorGUILayout.Slider("Scrub Time (s)", animTime, 0f, animClip.length);
            if (EditorGUI.EndChangeCheck())
            {
                SampleAnimationIfPresent(animTime);
                Repaint();
            }

            EditorGUILayout.BeginHorizontal();
            batchStartTime = Mathf.Clamp(EditorGUILayout.FloatField("Start (s)", batchStartTime), 0f, animClip.length);
            batchEndTime = Mathf.Clamp(EditorGUILayout.FloatField("End (s)", batchEndTime), batchStartTime, animClip.length);
            batchFps = Mathf.Clamp(EditorGUILayout.IntField("FPS", batchFps), 1, 120);
            EditorGUILayout.EndHorizontal();

            simulatePhysicsInPlayMode = EditorGUILayout.Toggle("Simulate Physics (Play Mode)", simulatePhysicsInPlayMode);

            int frameCount = CalculateBatchFrameCount();
            EditorGUILayout.LabelField($"Sequence Frames: {frameCount}", EditorStyles.miniLabel);
        }

        EditorGUILayout.Space();

        GUI.enabled = sourceCharacter != null && !isCapturingSequence;
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Save Transparent PNG...", GUILayout.Height(28)))
        {
            SavePng();
        }
        GUI.enabled = sourceCharacter != null && animClip != null && !isCapturingSequence;
        if (GUILayout.Button("Batch Export Sequence...", GUILayout.Height(28)))
        {
            BatchExportSequence();
        }
        EditorGUILayout.EndHorizontal();
        GUI.enabled = true;

        // Live preview (skip PreviewScene rendering during Play Mode sequence capture so it never overwrites previewRt)
        if (sourceCharacter != null)
        {
            if (!isCapturingSequence)
            {
                EnsurePreviewScene();
                if (previewClone == null)
                    RebuildPreviewClone();

                if (liveSyncCamera)
                    SyncFromSceneViewCamera();

                if (Event.current.type == EventType.Repaint || previewRt == null)
                    RenderPreview();
            }

            if (previewRt != null)
            {
                EditorGUILayout.Space();
                Rect previewRect = GUILayoutUtility.GetAspectRect((float)renderWidth / renderHeight, GUILayout.ExpandWidth(true), GUILayout.MaxHeight(360));
                EditorGUI.DrawTextureTransparent(previewRect, previewRt, ScaleMode.ScaleToFit);
            }
        }
    }

    private void SyncFromSceneViewCamera(SceneView overrideView = null)
    {
        SceneView view = overrideView ?? SceneView.lastActiveSceneView;
        if (view == null && SceneView.sceneViews.Count > 0)
            view = SceneView.sceneViews[0] as SceneView;

        Camera sceneCam = view != null ? view.camera : null;
        if (sceneCam == null)
            return;

        camPosition = sceneCam.transform.position;
        camRotation = sceneCam.transform.rotation;
        camFov = sceneCam.fieldOfView;
        camOrthographic = sceneCam.orthographic;
        camOrthoSize = sceneCam.orthographicSize;
        camNearClip = Mathf.Max(0.005f, sceneCam.nearClipPlane);
        camFarClip = Mathf.Max(camNearClip + 1f, sceneCam.farClipPlane);
    }

    private void EnsurePreviewScene()
    {
        if (hasPreviewScene && previewScene.IsValid())
            return;

        previewScene = EditorSceneManager.NewPreviewScene();
        hasPreviewScene = true;

        var camGo = new GameObject("PortraitCamera") { hideFlags = HideFlags.HideAndDontSave };
        SceneManager.MoveGameObjectToScene(camGo, previewScene);
        previewCam = camGo.AddComponent<Camera>();
        previewCam.scene = previewScene;
        previewCam.clearFlags = CameraClearFlags.SolidColor;
        previewCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
        previewCam.nearClipPlane = 0.05f;
        previewCam.farClipPlane = 100f;
        DisableUrpPostProcessing(camGo);

        var keyGo = new GameObject("KeyLight") { hideFlags = HideFlags.HideAndDontSave };
        SceneManager.MoveGameObjectToScene(keyGo, previewScene);
        keyLight = keyGo.AddComponent<Light>();
        keyLight.type = LightType.Directional;

        var rimGo = new GameObject("RimLight") { hideFlags = HideFlags.HideAndDontSave };
        SceneManager.MoveGameObjectToScene(rimGo, previewScene);
        rimLight = rimGo.AddComponent<Light>();
        rimLight.type = LightType.Directional;
    }

    private void RebuildPreviewClone()
    {
        DestroyAnimGraph();

        if (previewClone != null)
        {
            DestroyImmediate(previewClone);
            previewClone = null;
        }

        if (sourceCharacter == null)
            return;

        EnsurePreviewScene();

        previewClone = Instantiate(sourceCharacter);
        previewClone.name = sourceCharacter.name + "_PortraitClone";
        previewClone.hideFlags = HideFlags.HideAndDontSave;
        SceneManager.MoveGameObjectToScene(previewClone, previewScene);

        foreach (SkinnedMeshRenderer smr in previewClone.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            smr.updateWhenOffscreen = true;
        }

        RebuildAnimGraph();
        SampleAnimationIfPresent(animTime);
    }

    private void RebuildAnimGraph()
    {
        DestroyAnimGraph();

        if (previewClone == null || animClip == null)
            return;

        Animator animator = previewClone.GetComponentInChildren<Animator>();
        if (animator == null)
            return;

        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        animGraph = PlayableGraph.Create("VivaPortraitAnimPreview");
        animGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);

        var output = AnimationPlayableOutput.Create(animGraph, "Animation", animator);
        animClipPlayable = AnimationClipPlayable.Create(animGraph, animClip);
        animClipPlayable.SetApplyFootIK(false);
        output.SetSourcePlayable(animClipPlayable);
    }

    private void DestroyAnimGraph()
    {
        if (animGraph.IsValid())
        {
            animGraph.Destroy();
        }
    }

    private void SampleAnimationIfPresent(float time)
    {
        if (animClip == null || previewClone == null)
            return;

        float clamped = Mathf.Clamp(time, 0f, animClip.length);

        if (animGraph.IsValid() && animClipPlayable.IsValid())
        {
            animClipPlayable.SetTime(clamped);
            animGraph.Evaluate(0f);
        }
        else
        {
            animClip.SampleAnimation(previewClone, clamped);
        }
    }

    private int CalculateBatchFrameCount()
    {
        if (animClip == null)
            return 0;

        float duration = Mathf.Max(0f, batchEndTime - batchStartTime);
        return Mathf.Max(1, Mathf.FloorToInt(duration * batchFps) + 1);
    }

    private void RenderPreview()
    {
        if (!hasPreviewScene || previewCam == null)
            return;

        if (previewRt == null || previewRt.width != renderWidth || previewRt.height != renderHeight)
        {
            ReleasePreviewRt();
            previewRt = new RenderTexture(renderWidth, renderHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                antiAliasing = 4,
                hideFlags = HideFlags.HideAndDontSave
            };
            previewRt.Create();
        }

        previewCam.transform.SetPositionAndRotation(camPosition, camRotation);
        previewCam.fieldOfView = camFov;
        previewCam.orthographic = camOrthographic;
        previewCam.orthographicSize = camOrthoSize;
        previewCam.nearClipPlane = camNearClip;
        previewCam.farClipPlane = camFarClip;
        previewCam.targetTexture = previewRt;

        if (keyLight != null)
        {
            keyLight.intensity = keyLightIntensity;
            keyLight.transform.rotation = Quaternion.Euler(keyLightAngles.x, keyLightAngles.y, 0f);
        }

        if (rimLight != null)
        {
            rimLight.intensity = rimLightIntensity;
            rimLight.transform.rotation = Quaternion.Euler(rimLightAngles.x, rimLightAngles.y, 0f);
        }

        previewCam.Render();
        previewCam.targetTexture = null;
    }

    private void SavePng()
    {
        string defaultName = sourceCharacter != null ? sourceCharacter.name + "_portrait.png" : "portrait.png";
        string path = EditorUtility.SaveFilePanel("Save Transparent Portrait PNG", "Assets/Character Exports", defaultName, "png");
        if (string.IsNullOrEmpty(path))
            return;

        PrepareForCapture();

        var tex = new Texture2D(renderWidth, renderHeight, TextureFormat.RGBA32, false);
        try
        {
            byte[] pngBytes = CapturePreviewToPng(tex);
            File.WriteAllBytes(path, pngBytes);
            EditorUtility.RevealInFinder(path);
            Debug.Log($"[VivaPortraitRenderer] Saved {renderWidth}x{renderHeight} transparent PNG to: {path}");
        }
        finally
        {
            DestroyImmediate(tex);
        }
    }

    private void BatchExportSequence()
    {
        if (sourceCharacter == null || animClip == null)
            return;

        string folder = EditorUtility.SaveFolderPanel("Select Sequence Output Folder", "Assets/Character Exports", sourceCharacter.name + "_sequence");
        if (string.IsNullOrEmpty(folder))
            return;

        if (simulatePhysicsInPlayMode)
        {
            if (Application.isPlaying)
            {
                StartPlayModeBatch(folder, exitPlayWhenDone: false);
            }
            else
            {
                SessionState.SetString(PendingBatchKey, folder);
                SessionState.SetBool(AutoExitPlayKey, true);
                EditorApplication.isPlaying = true;
            }
            return;
        }

        RunEditModeBatch(folder);
    }

    private void TryStartPendingPlayModeBatch()
    {
        string folder = SessionState.GetString(PendingBatchKey, string.Empty);
        if (string.IsNullOrEmpty(folder))
            return;

        bool autoExit = SessionState.GetBool(AutoExitPlayKey, false);
        SessionState.EraseString(PendingBatchKey);
        SessionState.EraseBool(AutoExitPlayKey);

        StartPlayModeBatch(folder, autoExit);
    }

    private void StartPlayModeBatch(string folder, bool exitPlayWhenDone)
    {
        if (sourceCharacter == null || animClip == null)
            return;

        StopActiveRunner();
        DestroyAnimGraph();

        // Bind PlayableGraph directly to the live scene character so MagicaCloth2 & SpringBones simulate natively
        Animator liveAnimator = sourceCharacter.GetComponentInChildren<Animator>();
        RuntimeAnimatorController prevController = null;
        PlayableGraph liveGraph = default;
        AnimationClipPlayable liveClipPlayable = default;

        if (liveAnimator != null)
        {
            prevController = liveAnimator.runtimeAnimatorController;
            liveAnimator.runtimeAnimatorController = null; // prevent controller state machine from fighting PlayableGraph
            liveAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            liveGraph = PlayableGraph.Create("VivaPortraitLiveCapture");
            liveGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var output = AnimationPlayableOutput.Create(liveGraph, "Animation", liveAnimator);
            liveClipPlayable = AnimationClipPlayable.Create(liveGraph, animClip);
            liveClipPlayable.SetApplyFootIK(false);
            output.SetSourcePlayable(liveClipPlayable);
        }

        // Create temporary camera & lights in the active scene; URP renders liveCam natively into previewRt
        if (previewRt == null || previewRt.width != renderWidth || previewRt.height != renderHeight)
        {
            ReleasePreviewRt();
            previewRt = new RenderTexture(renderWidth, renderHeight, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                antiAliasing = 4,
                hideFlags = HideFlags.HideAndDontSave
            };
            previewRt.Create();
        }

        var camGo = new GameObject("LivePortraitCamera") { hideFlags = HideFlags.HideAndDontSave };
        Camera liveCam = camGo.AddComponent<Camera>();
        liveCam.enabled = false; // driven explicitly in LateUpdate after cloth/springbone simulation
        liveCam.clearFlags = CameraClearFlags.SolidColor;
        liveCam.backgroundColor = new Color(0f, 0f, 0f, 0f);
        liveCam.cullingMask = -1;
        liveCam.nearClipPlane = camNearClip;
        liveCam.farClipPlane = camFarClip;
        DisableUrpPostProcessing(camGo);

        var keyGo = new GameObject("LiveKeyLight") { hideFlags = HideFlags.HideAndDontSave };
        Light liveKey = keyGo.AddComponent<Light>();
        liveKey.type = LightType.Directional;

        var rimGo = new GameObject("LiveRimLight") { hideFlags = HideFlags.HideAndDontSave };
        Light liveRim = rimGo.AddComponent<Light>();
        liveRim.type = LightType.Directional;

        var charRenderers = new HashSet<Renderer>(sourceCharacter.GetComponentsInChildren<Renderer>(true));
        var savedOffscreen = new List<(SkinnedMeshRenderer smr, bool prevOffscreen)>();
        foreach (SkinnedMeshRenderer smr in sourceCharacter.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            savedOffscreen.Add((smr, smr.updateWhenOffscreen));
            smr.updateWhenOffscreen = true;
        }

        var runnerGo = new GameObject("PortraitCaptureRunner") { hideFlags = HideFlags.HideAndDontSave };
        activeRunner = runnerGo.AddComponent<VivaPortraitCaptureRunner>();

        isCapturingSequence = true;
        int frameCount = CalculateBatchFrameCount();

        activeRunner.Begin(
            frameCount,
            batchFps,
            batchStartTime,
            animClip.length,
            t =>
            {
                if (liveGraph.IsValid() && liveClipPlayable.IsValid())
                {
                    liveClipPlayable.SetTime(Mathf.Clamp(t, 0f, animClip.length));
                    liveGraph.Evaluate(0f);
                }
                else
                {
                    animClip.SampleAnimation(sourceCharacter, Mathf.Clamp(t, 0f, animClip.length));
                }
            },
            tex =>
            {
                if (liveSyncCamera)
                    SyncFromSceneViewCamera();

                liveCam.transform.SetPositionAndRotation(camPosition, camRotation);
                liveCam.fieldOfView = camFov;
                liveCam.orthographic = camOrthographic;
                liveCam.orthographicSize = camOrthoSize;
                liveCam.nearClipPlane = camNearClip;
                liveCam.farClipPlane = camFarClip;
                liveCam.targetTexture = previewRt;

                liveKey.intensity = keyLightIntensity;
                liveKey.transform.rotation = Quaternion.Euler(keyLightAngles.x, keyLightAngles.y, 0f);
                liveRim.intensity = rimLightIntensity;
                liveRim.transform.rotation = Quaternion.Euler(rimLightAngles.x, rimLightAngles.y, 0f);

                var hiddenRenderers = new List<(Renderer r, bool prevForceOff)>();
                foreach (Renderer r in FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                {
                    if (!charRenderers.Contains(r))
                    {
                        hiddenRenderers.Add((r, r.forceRenderingOff));
                        r.forceRenderingOff = true;
                    }
                }

                try
                {
                    liveCam.Render();
                }
                finally
                {
                    for (int i = 0; i < hiddenRenderers.Count; i++)
                    {
                        if (hiddenRenderers[i].r != null)
                            hiddenRenderers[i].r.forceRenderingOff = hiddenRenderers[i].prevForceOff;
                    }
                    liveCam.targetTexture = null;
                }

                return ReadRenderTextureToPng(previewRt, tex);
            },
            renderWidth,
            renderHeight,
            folder,
            sourceCharacter.name,
            exported =>
            {
                if (liveCam != null) liveCam.targetTexture = null;
                if (liveGraph.IsValid()) liveGraph.Destroy();
                if (liveAnimator != null) liveAnimator.runtimeAnimatorController = prevController;
                for (int i = 0; i < savedOffscreen.Count; i++)
                {
                    if (savedOffscreen[i].smr != null)
                        savedOffscreen[i].smr.updateWhenOffscreen = savedOffscreen[i].prevOffscreen;
                }
                if (camGo != null) DestroyImmediate(camGo);
                if (keyGo != null) DestroyImmediate(keyGo);
                if (rimGo != null) DestroyImmediate(rimGo);

                isCapturingSequence = false;
                EditorUtility.RevealInFinder(folder);
                Debug.Log($"[VivaPortraitRenderer] Play Mode exported {exported}/{frameCount} frames (live scene physics) to: {folder}");
                if (exitPlayWhenDone && Application.isPlaying)
                {
                    EditorApplication.isPlaying = false;
                }
                Repaint();
            });
    }

    private byte[] ReadRenderTextureToPng(RenderTexture rt, Texture2D targetTex)
    {
        RenderTexture prevActive = RenderTexture.active;
        RenderTexture.active = rt;
        targetTex.ReadPixels(new Rect(0, 0, renderWidth, renderHeight), 0, 0);
        targetTex.Apply();
        RenderTexture.active = prevActive;

        return targetTex.EncodeToPNG();
    }

    private void StopActiveRunner()
    {
        if (activeRunner != null)
        {
            activeRunner.CancelAndDestroy();
            activeRunner = null;
        }
        isCapturingSequence = false;
    }

    private void RunEditModeBatch(string folder)
    {
        PrepareForCapture();

        int frameCount = CalculateBatchFrameCount();
        string baseName = sourceCharacter.name;
        var tex = new Texture2D(renderWidth, renderHeight, TextureFormat.RGBA32, false);
        int exported = 0;

        try
        {
            for (int i = 0; i < frameCount; i++)
            {
                float t = Mathf.Min(animClip.length, batchStartTime + (float)i / batchFps);
                if (EditorUtility.DisplayCancelableProgressBar(
                    "Exporting Animation Sequence",
                    $"Frame {i + 1}/{frameCount} (t={t:F2}s)",
                    (float)(i + 1) / frameCount))
                {
                    break;
                }

                SampleAnimationIfPresent(t);
                byte[] pngBytes = CapturePreviewToPng(tex);
                string filePath = Path.Combine(folder, $"{baseName}_{i:D4}.png");
                File.WriteAllBytes(filePath, pngBytes);
                exported++;
            }
        }
        finally
        {
            EditorUtility.ClearProgressBar();
            DestroyImmediate(tex);
            SampleAnimationIfPresent(animTime); // restore scrubber pose
        }

        EditorUtility.RevealInFinder(folder);
        Debug.Log($"[VivaPortraitRenderer] Exported {exported}/{frameCount} frames to: {folder}");
    }

    private void PrepareForCapture()
    {
        EnsurePreviewScene();
        if (previewClone == null)
            RebuildPreviewClone();
        if (liveSyncCamera)
            SyncFromSceneViewCamera();
    }

    private byte[] CapturePreviewToPng(Texture2D targetTex)
    {
        RenderPreview();

        RenderTexture prevActive = RenderTexture.active;
        RenderTexture.active = previewRt;
        targetTex.ReadPixels(new Rect(0, 0, renderWidth, renderHeight), 0, 0);
        targetTex.Apply();
        RenderTexture.active = prevActive;

        return targetTex.EncodeToPNG();
    }

    private void CleanupPreviewScene()
    {
        DestroyAnimGraph();

        if (previewClone != null)
        {
            DestroyImmediate(previewClone);
            previewClone = null;
        }

        if (hasPreviewScene && previewScene.IsValid())
        {
            EditorSceneManager.ClosePreviewScene(previewScene);
        }

        hasPreviewScene = false;
        previewCam = null;
        keyLight = null;
        rimLight = null;
    }

    private void ReleasePreviewRt()
    {
        if (previewRt != null)
        {
            previewRt.Release();
            DestroyImmediate(previewRt);
            previewRt = null;
        }
    }

    private static void DisableUrpPostProcessing(GameObject camGo)
    {
        // Use reflection so VivaVrmPrep.Editor stays decoupled from the URP assembly
        Type urpCamDataType = Type.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime");
        if (urpCamDataType == null)
            return;

        Component camData = camGo.GetComponent(urpCamDataType) ?? camGo.AddComponent(urpCamDataType);
        PropertyInfo postProcProp = urpCamDataType.GetProperty("renderPostProcessing", BindingFlags.Public | BindingFlags.Instance);
        postProcProp?.SetValue(camData, false);
    }
}

[DefaultExecutionOrder(32000)]
internal class VivaPortraitCaptureRunner : MonoBehaviour
{
    private bool active;
    private bool cancelled;
    private int frameCount;
    private int currentFrame;
    private int fps;
    private float startTime;
    private float clipLength;
    private Action<float> sampleFrame;
    private Func<Texture2D, byte[]> capturePng;
    private string folder;
    private string baseName;
    private Action<int> onComplete;
    private int prevCaptureFps;
    private Texture2D reusableTex;
    private int exported;

    public void Begin(
        int frameCount,
        int fps,
        float startTime,
        float clipLength,
        Action<float> sampleFrame,
        Func<Texture2D, byte[]> capturePng,
        int width,
        int height,
        string folder,
        string baseName,
        Action<int> onComplete)
    {
        this.frameCount = frameCount;
        this.fps = fps;
        this.startTime = startTime;
        this.clipLength = clipLength;
        this.sampleFrame = sampleFrame;
        this.capturePng = capturePng;
        this.folder = folder;
        this.baseName = baseName;
        this.onComplete = onComplete;

        currentFrame = 0;
        exported = 0;
        cancelled = false;
        active = true;

        prevCaptureFps = Time.captureFramerate;
        Time.captureFramerate = fps;
        reusableTex = new Texture2D(width, height, TextureFormat.RGBA32, false);
    }

    public void CancelAndDestroy()
    {
        cancelled = true;
        Cleanup();
        DestroyImmediate(gameObject);
    }

    private void Update()
    {
        if (!active || cancelled)
            return;

        if (currentFrame >= frameCount)
        {
            Finish();
            return;
        }

        float t = Mathf.Min(clipLength, startTime + (float)currentFrame / fps);
        sampleFrame?.Invoke(t);
    }

    private void LateUpdate()
    {
        if (!active || cancelled || currentFrame >= frameCount)
            return;

        float t = Mathf.Min(clipLength, startTime + (float)currentFrame / fps);
        if (EditorUtility.DisplayCancelableProgressBar(
            "Exporting Animation Sequence (Play Mode)",
            $"Frame {currentFrame + 1}/{frameCount} (t={t:F2}s)",
            (float)(currentFrame + 1) / frameCount))
        {
            cancelled = true;
            Finish();
            return;
        }

        byte[] pngBytes = capturePng(reusableTex);
        string filePath = Path.Combine(folder, $"{baseName}_{currentFrame:D4}.png");
        File.WriteAllBytes(filePath, pngBytes);
        exported++;
        currentFrame++;

        if (currentFrame >= frameCount)
        {
            Finish();
        }
    }

    private void Finish()
    {
        active = false;
        Cleanup();
        onComplete?.Invoke(exported);
        DestroyImmediate(gameObject);
    }

    private void Cleanup()
    {
        active = false;
        Time.captureFramerate = prevCaptureFps;
        EditorUtility.ClearProgressBar();
        if (reusableTex != null)
        {
            DestroyImmediate(reusableTex);
            reusableTex = null;
        }
    }
}
