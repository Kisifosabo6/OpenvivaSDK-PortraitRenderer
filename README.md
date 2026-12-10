# Character Portrait Renderer

Standalone Unity Editor UPM package for rendering transparent-background character portraits and PNG animation sequences from the Scene View camera angle, with optional Play Mode capture for cloth, hair, and wind physics (e.g., MagicaCloth2 / SpringBones).

## Installation (UPM Git URL)

1. Open **Window → Package Manager**.
2. Click **+** → **Add package from git URL...**
3. Paste the repository URL:
   `https://github.com/Kisifosabo6/OpenvivaSDK-PortraitRenderer.git`

## Usage

Open **Tools → Character Portrait Renderer**:
- Assign a scene character and frame it in the **Scene View** (`Live Sync Scene Camera` tracks your Scene View camera automatically).
- Adjust **Width / Height**, **Field of View**, and **Key / Rim** directional lights.
- Optionally assign an **Animation Clip** to scrub poses in Edit Mode or click **Batch Export Sequence...** (with **Simulate Physics (Play Mode)** enabled to capture live cloth/hair/wind simulation).
