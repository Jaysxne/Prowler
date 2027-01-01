<p align="center">
  <img src="Prowl.Editor/Resources/prowl-icon.png" width="160" alt="Prowler logo">
</p>

<h1 align="center">Prowler</h1>

<p align="center">The <a href="https://github.com/ProwlEngine/Prowl">Prowl</a> game engine, with Luau scripting beside C#.</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/github/license/Jaysxne/Prowler?style=flat-square" alt="License"></a>
  <img src="https://img.shields.io/github/languages/top/Jaysxne/Prowler?style=flat-square" alt="Top language">
</p>

# <p align="center">🎮 An Open Source Unity-like Engine! 🎮</p>

<span id="readme-top"></span>

1. [About The Project](#-about-the-project-)
2. [Features](#-features-)
3. [Getting Started](#-getting-started-)
   * [Prerequisites](#prerequisites)
   * [Installation](#installation)
4. [Contributing](#-contributing-)
5. [Acknowledgments](#-acknowledgments-)
   * [Contributors](#contributors-)
   * [Dependencies](#dependencies-)
6. [License](#-license-)

# <span align="center">📝 About The Project 📝

Prowler is an open-source, **[MIT-licensed](LICENSE)** game engine in **C# on the latest .NET**, and a fork of [Prowl](https://github.com/ProwlEngine/Prowl). It keeps everything Prowl has, including an API that feels familiar to _Unity_ developers, and adds:

- **[Luau scripting](Docs/LuauScripting.md)** with the same engine API as C#, live reload, and access to your own C# classes.
- **Type checking** with Luau's own solver, which knows the engine, its packages and your project.

```lua
local Spinner = {}
Spinner.Properties = { speed = 90 }

function Spinner:Start()
	self.angle = 0
end

function Spinner:Update(dt)
	self.angle += self.speed * dt
	self.Transform.LocalEulerAngles = Float3.new(0, self.angle, 0)
end

return Spinner
```

Prowler is based on **Prowl 1.0 Preview 5**, so expect breaking changes until Prowl's final 1.0 release, and back up your projects. The code, packages and project files keep the `Prowl` name.

The screenshots below are from Prowl.

<img width="100%" alt="image 5" src="https://i.imgur.com/hDXtuv5.png" />

| ![Screenshot](https://i.imgur.com/khCaEB5.png) | ![Screenshot](https://i.imgur.com/qNeMvC4.jpeg) |
| :-: | :-: |
| ![image](https://i.imgur.com/xooqeDx.png) | ![image](https://i.imgur.com/zbCJOwI.png) |
| ![UntitledFLightModel](https://i.imgur.com/TkJOmw9.png) | ![Untitled](https://i.imgur.com/BXn31d0.png) |
| ![UntitledFLightModel](https://i.imgur.com/rLGLo7h.png) | ![Untitled](https://i.imgur.com/jbKCif2.png) |

# <span align="center">✨ Features ✨</span>

-   **General:**
    - Cross-Platform! Windows, Linux & Mac, for both the Editor and exported builds with Andriod under development!
    - Unity-like Editor & Scripting API
    - C# Scripting with .NET 11, compiled in process with Roslyn
    - [Luau scripting](Docs/LuauScripting.md) beside C#, with live reload and type checking
    - GameObject & Component Architecture
    - **Prowl.Runtime works fully standalone from the Editor** - reference it directly and ship a game with zero Editor dependency
    - Custom Immediate Mode UI ([Paper](Anthology/Paper)), Editor built on top of [Origami](Anthology/Origami)
    - Vector Graphics & Text Rendering via [Quill](Anthology/Quill)
    - `GameTask` async API (`MainThread`, `WorkerThread`, `NextFrame`, `Delay`, `WaitUntil`) with per session cancellation
    - Roslyn analyzers that catch common scripting mistakes (component constructors, blocking waits, `?.` on engine objects)
    - Serialization via [Prowl.Echo](Anthology/Echo)
    - Tags & Layers System
    - Scenes with `Scene.Environment` (sky, ambient, fog), async load handles, additive sections and persistent objects
    - Prefabs
        - Apply, Revert, Break Instance & Override Tracking
    - Input Action System with Composites & Processors
        - `.inputactions` assets with a dedicated editor
        - Action phases (Disabled / Started / Performed / Cancelled)
        - Composite bindings (WASD to Float2, D-pad, etc.) for keyboard, mouse, gamepad & XR controllers
    - GameObject-Based UI, including World Space UI
        - `RectTransform`-driven layout, Buttons, Toggles, Sliders, Dropdowns, layout groups, drag & drop event handlers
    - Math via [Prowl.Vector](Anthology/Vector)
        - SIMD backed vectors, Matrices (`Float4x4`), Quaternions, Transform2D
        - Shapes: AABB, Bounds, Frustum, Cone, Ray, Plane, LineSegment, Rect
        - Mesh editing operators & Quadric mesh simplification
    - Frame Stats profiler with custom scopes

-   **Editor:**
    - Scene View, Hierarchy, Inspector, Project Browser, Console, Game View, Frame Stats
    - Custom Component Editors, Property Editors, and Scene View Editors
    - Transform Gizmos (Move, Rotate, Scale), shift drag to duplicate
    - Undo/Redo System
    - Dockable & Resizable Panels with Layout Persistence and Panel Maximize
    - Drag & Drop (Assets, GameObjects, Components)
    - Multi-Select & Search/Filtering in Editor Panels
    - Asset Thumbnail Generation & 3D Previews
    - Animation Graph, Avatar, Animation Curve & Gradient Editors, plus a Ragdoll Generator
    - Volume Profile, Input Action, Sprite and Terrain Editors
    - Rebindable Shortcut/Hotkey System
    - 12 built in Themes with Customizable Color Palettes, sizing and wallpapers
    - Playtest directly in the Editor
    - Hot-Reloading Scripts
    - Localization - English, German, Spanish, French, Italian, Japanese, Korean, Polish, Portuguese, Russian, Turkish & Chinese
    - Managed & Native Plugins with Assembly Definitions
    - **Prowl CLI** - drive a running editor from scripts or AI agents, projects ship with agent skills

-   **Graphics Rendering:**
    - Vulkan via [Prowl.Graphite](Anthology/Graphite) (MoltenVK on macOS)
    - GPU Driven Renderer: render graph, dedicated render thread, bindless textures, vertex pulling, multi draw indirect
    - Camera relative rendering
    - H-Forward Lighting and cached static shadows
    - Render Features API and pluggable Camera Pipelines for custom passes and designs
    - Prism, a fully managed GLSL to SPIR-V compiler, with async variant compiles, a SPIR-V cache and shaders precompiled into builds
    - Lit & Unlit Shaders, Surface Shaders, Material Variants, Shader Keywords/Variants
    - HDR & PBR (Physically Based Rendering) - Metallic Workflow
        - Albedo, Normal, Surface (AO / Roughness / Metallic), Emission, Parallax, Translucency & Anisotropy
    - Compute Shaders & Compute Buffers
    - Mesh Renderer & Skinned Mesh Renderer with GPU Blendshapes
    - Line Renderer
    - Sprites, with Sprite Sheet slicing (Grid, Isometric & Automatic alpha-based slicing) and a dedicated Sprite Editor
    - Render Textures, Texture3D & Cubemaps
    - Lights: Directional, Point, Spot and Area (Rect, Disk, Tube)
        - Sphere lights, sun disk, Light Cookies & IES Profiles
        - Shadow Atlas with static caching and screen size driven resolution
        - Cascaded Shadow Maps for Directional Lights (up to 4 cascades)
        - Point Light Shadows
        - Hard, Tent & Contact Hardening shadow filters
    - Decals (Albedo, Normal & Mask)
    - Reflection Probes (Baked & Realtime) with box projection and a Sky Probe
    - UV-Unwrapping via [Prowl.Unwrapper](Anthology/Unwrapper), Progressive Lightmapper via [Prowl.Photonic](Anthology/Photonic)
    - Baked Light Probes
    - Skies: Procedural Atmosphere, Gradient, Cubemap, Panorama & Six Sided
    - Volumetric Clouds & Volumetric Fog
    - Camera Stacking, Camera Cuts & Debug View Modes
    - Tonemapping (ACES, AgX, Reinhard, RomBinDaHouse, Uncharted 2)
    - Anti Aliasing: FXAA, SMAA & TAA
    - Volume based Post Processing with global & local volumes
        - Auto Exposure, Bloom, GTAO, Screen Space Reflections, Motion Blur, Depth of Field, God Rays
        - Vignette, Chromatic Aberration, Film Grain, Color Grading, Color Lookup (LUT), Sharpen, Edge Detection, Pixelation
        - Custom Post Effects
    - Transparency & Refraction
    - Terrain System
        - Quadtree LOD
        - Heightmap & Splatmap Painting
        - Grass, Details & Trees
        - Holes
    - Particle System
        - Shape, Emission, Sub Emitters, Texture Sheet Animation, Trails, Collision, Forces, Over Lifetime and by Speed modules
        - Local & World Simulation Spaces

-   **Animation:**
    - `Animator` with Animation Graphs via [Prowl.Motion](Anthology/Motion), about 90 nodes
    - State Machines, Blend Spaces, Layers & Masks, Inertial Blending
    - Humanoid Avatars with Retargeting between rigs
    - IK (Two Bone, Look At, Aim), Foot Grounding, Root Motion & Warping
    - Active Ragdolls with muscles & pinning

-   **Physics:**
    - Physics using [Jitter Physics 2](https://github.com/notgiven688/jitterphysics2)
    - Colliders: Box, Sphere, Capsule, Cylinder, Cone, Mesh (Convex or Concave), Terrain
    - Wheel Collider with friction curves, weight transfer, Anti Roll Bars & per surface grip
    - Joints & Constraints: Ball Socket, Hinge Joint, Hinge Angle, Fixed Angle, Cone Limit, Distance Limit, Twist Angle, Prismatic, Universal, Point On Line, Point On Plane, Angular Motor, Linear Motor, Drive
    - Character Controller with moving platforms, custom gravity, steps & slopes
    - Trigger Volumes & Collision Callbacks
    - Collision Layers & Filtering (LayerMask)
    - Raycasting & Shape Query API

-   **Navigation:**
    - NavMesh via [Prowl.Recast](Anthology/Recast)
    - NavMesh Surfaces, Agents, Obstacles (carving), Links & Modifiers
    - Area costs, Crowd Steering, background baking & partial rebuilds

-   **Audio:**
    - Audio via miniaudio
    - Spatial 3D Audio with Attenuation & Doppler
    - Audio Mixers & Groups
    - Effect chain (Delay, Distortion, Biquad Filter, Reverb, Phaser) + custom `IAudioEffect`

-   **VR:**
    - Desktop VR through OpenXR (SteamVR, Meta and other runtimes)
    - Stereo rendering with multiview
    - Controllers, Haptics, Hand Tracking & Eye Gaze
    - World Space UI Pointers

-   **Asset Pipeline:**
    - GUID-Based Asset References with Meta Files
    - One object per asset, refilled in place on reimport
    - Import Caching & File Watching for Auto-Reimport
    - Custom Importers via Attributes
    - Sub-Assets with Deterministic GUIDs
    - Forward & Reverse Dependency Tracking
    - Async Loading & Residency Management with a memory budget
    - Runtime Asset Mounting (folders, zips, HTTP) and Runtime Importers for mods & user content
    - Supported Formats:
        - Models: GLTF, GLB, OBJ, FBX (via [Prowl.Clay](Anthology/Clay))
        - Textures: PNG, JPG, BMP, GIF, TGA, TIFF, WEBP, PSD, DDS, EXR, HDR and more (via [Prowl.Aperture](Anthology/Aperture))
        - Audio: WAV, MP3, OGG, FLAC
        - Fonts: TTF, OTF

-   **Build System:**
    - Build to Standalone Application
    - Packed Asset Files (.prowlpak)
    - Only exports used assets
    - Used Shader Variants precompiled into the build
    - Per-platform build profiles
    - Native AOT Player Builds (experimental)
    - Supports Windows, Mac & Linux (Andriod under development)

-   **Samples:**
    - HelloProwl, Rendering, ManyLights, Physics, Controller, Vehicle, Particle, Scripting, VRBasics & VR Showcases under `Samples/Runtime`

<p align="right">(<a href="#readme-top">back to top</a>)</p>

# <span align="center">🚀 Getting Started 🚀</span>

Prowler has no releases of its own yet, so build it from source.

### Prerequisites

* [.NET 11](https://dotnet.microsoft.com/en-us/download/dotnet/11.0)
* A GPU with Vulkan 1.2 support (macOS runs through MoltenVK)

### Installation

1. Clone the repo with `git clone -b luau-scripting https://github.com/Jaysxne/Prowler.git`
2. Open `Prowl.slnx` with your editor ([Visual Studio](https://visualstudio.microsoft.com/), [VSCode](https://code.visualstudio.com/), [Rider](https://www.jetbrains.com/rider/), etc.)
3. Build and run `Prowl.Editor`
4. That's it! 😄 🎉
<p align="right">(<a href="#readme-top">back to top</a>)</p>

# <span align="center">🤝 Contributing 🤝</span>

Most of this engine is made by the Prowl team. To help with the engine itself, see the [Prowl contributing guide](https://github.com/ProwlEngine/Prowl/blob/main/CONTRIBUTING.md).

<p align="right">(<a href="#readme-top">back to top</a>)</p>

# <span align="center">🙏 Acknowledgments 🙏</span>

- [Prowl](https://github.com/ProwlEngine/Prowl) and its contributors, who made the engine Prowler is built on.
- [Luau](https://luau.org), the scripting language and type solver.
- Hat tip to the creators of [Raylib](https://github.com/raysan5/raylib), While we are no longer based upon it, it has shaved off hours of development time getting the engine to a usable state.

## Contributors 🌟

The people who made Prowl:

<!-- readme: collaborators,contributors -start -->
<table>
	<tbody>
		<tr>
            <td align="center">
                <a href="https://github.com/michaelsakharov">
                    <img src="https://avatars.githubusercontent.com/u/8621606?v=4" width="100;" alt="michaelsakharov"/>
                    <br />
                    <sub><b>Wulferis</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/sinnwrig">
                    <img src="https://avatars.githubusercontent.com/u/116330012?v=4" width="100;" alt="sinnwrig"/>
                    <br />
                    <sub><b>Kai Angulo</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/paulbartrum">
                    <img src="https://avatars.githubusercontent.com/u/1572571?v=4" width="100;" alt="paulbartrum"/>
                    <br />
                    <sub><b>paulbartrum</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Acissathar">
                    <img src="https://avatars.githubusercontent.com/u/10227954?v=4" width="100;" alt="Acissathar"/>
                    <br />
                    <sub><b>Will</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/dimmerly">
                    <img src="https://avatars.githubusercontent.com/u/223179705?v=4" width="100;" alt="dimmerly"/>
                    <br />
                    <sub><b>Dimmer</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/PaperPrototype">
                    <img src="https://avatars.githubusercontent.com/u/48071553?v=4" width="100;" alt="PaperPrototype"/>
                    <br />
                    <sub><b>Abdiel Lopez</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/jhm-ciberman">
                    <img src="https://avatars.githubusercontent.com/u/7988351?v=4" width="100;" alt="jhm-ciberman"/>
                    <br />
                    <sub><b>Javier "Ciberman" Mora</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/xZekro51">
                    <img src="https://avatars.githubusercontent.com/u/28503323?v=4" width="100;" alt="xZekro51"/>
                    <br />
                    <sub><b>Paolo</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/mic-code">
                    <img src="https://avatars.githubusercontent.com/u/26720201?v=4" width="100;" alt="mic-code"/>
                    <br />
                    <sub><b>Michael Yuen</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/brmassa">
                    <img src="https://avatars.githubusercontent.com/u/13696218?v=4" width="100;" alt="brmassa"/>
                    <br />
                    <sub><b>Bruno Massa</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Exanite">
                    <img src="https://avatars.githubusercontent.com/u/42710136?v=4" width="100;" alt="Exanite"/>
                    <br />
                    <sub><b>William Chen</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Tryibion">
                    <img src="https://avatars.githubusercontent.com/u/71274967?v=4" width="100;" alt="Tryibion"/>
                    <br />
                    <sub><b>Chandler Cox</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/BayouBushBaby">
                    <img src="https://avatars.githubusercontent.com/u/33499280?v=4" width="100;" alt="BayouBushBaby"/>
                    <br />
                    <sub><b>BayouBushBaby</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/EJTP">
                    <img src="https://avatars.githubusercontent.com/u/87308197?v=4" width="100;" alt="EJTP"/>
                    <br />
                    <sub><b>EJTP</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/ZedDevStuff">
                    <img src="https://avatars.githubusercontent.com/u/98429642?v=4" width="100;" alt="ZedDevStuff"/>
                    <br />
                    <sub><b>Kouame Benoit Junior Augustin</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/JothamR">
                    <img src="https://avatars.githubusercontent.com/u/5410231?v=4" width="100;" alt="JothamR"/>
                    <br />
                    <sub><b>Jotham</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Kuvrot">
                    <img src="https://avatars.githubusercontent.com/u/23508114?v=4" width="100;" alt="Kuvrot"/>
                    <br />
                    <sub><b>Jaime Arturo</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/IsaacMarovitz">
                    <img src="https://avatars.githubusercontent.com/u/42140194?v=4" width="100;" alt="IsaacMarovitz"/>
                    <br />
                    <sub><b>Isaac Marovitz</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/mberthaud">
                    <img src="https://avatars.githubusercontent.com/u/26536123?v=4" width="100;" alt="mberthaud"/>
                    <br />
                    <sub><b>Michael Berthaud</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/ZeppelinGames">
                    <img src="https://avatars.githubusercontent.com/u/31507417?v=4" width="100;" alt="ZeppelinGames"/>
                    <br />
                    <sub><b>Mark Saba</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/jaydenbgn">
                    <img src="https://avatars.githubusercontent.com/u/71205400?v=4" width="100;" alt="jaydenbgn"/>
                    <br />
                    <sub><b>jaydenbgn</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/MiniMe453">
                    <img src="https://avatars.githubusercontent.com/u/25212675?v=4" width="100;" alt="MiniMe453"/>
                    <br />
                    <sub><b>MiniMe453</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/10xJosh">
                    <img src="https://avatars.githubusercontent.com/u/55113224?v=4" width="100;" alt="10xJosh"/>
                    <br />
                    <sub><b>Josh Davis</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/ArtemkaKun">
                    <img src="https://avatars.githubusercontent.com/u/36485221?v=4" width="100;" alt="ArtemkaKun"/>
                    <br />
                    <sub><b>Artem Yurchenko</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/keithwill">
                    <img src="https://avatars.githubusercontent.com/u/33398353?v=4" width="100;" alt="keithwill"/>
                    <br />
                    <sub><b>Keith Williams</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/mrunion">
                    <img src="https://avatars.githubusercontent.com/u/5022458?v=4" width="100;" alt="mrunion"/>
                    <br />
                    <sub><b>Matt Runion</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Porphyri0n">
                    <img src="https://avatars.githubusercontent.com/u/119479540?v=4" width="100;" alt="Porphyri0n"/>
                    <br />
                    <sub><b>Erdoğan Başer</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/jihadkhawaja">
                    <img src="https://avatars.githubusercontent.com/u/47315122?v=4" width="100;" alt="jihadkhawaja"/>
                    <br />
                    <sub><b>Jay Khawaja</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/JaggerJo">
                    <img src="https://avatars.githubusercontent.com/u/13090415?v=4" width="100;" alt="JaggerJo"/>
                    <br />
                    <sub><b>Josua Jäger</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/peremunoz">
                    <img src="https://avatars.githubusercontent.com/u/73690199?v=4" width="100;" alt="peremunoz"/>
                    <br />
                    <sub><b>Pere Muñoz</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/ctzcs">
                    <img src="https://avatars.githubusercontent.com/u/47210521?v=4" width="100;" alt="ctzcs"/>
                    <br />
                    <sub><b>tianwen</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/treviasxk">
                    <img src="https://avatars.githubusercontent.com/u/24716901?v=4" width="100;" alt="treviasxk"/>
                    <br />
                    <sub><b>Trevias Xk</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/recore67">
                    <img src="https://avatars.githubusercontent.com/u/29689492?v=4" width="100;" alt="recore67"/>
                    <br />
                    <sub><b>salman ameeri</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/notgiven688">
                    <img src="https://avatars.githubusercontent.com/u/37874600?v=4" width="100;" alt="notgiven688"/>
                    <br />
                    <sub><b>notgiven688</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Ywingpilot2">
                    <img src="https://avatars.githubusercontent.com/u/136618828?v=4" width="100;" alt="Ywingpilot2"/>
                    <br />
                    <sub><b>Y wingpilot2</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/draxxris">
                    <img src="https://avatars.githubusercontent.com/u/24984408?v=4" width="100;" alt="draxxris"/>
                    <br />
                    <sub><b>draxxris</b></sub>
                </a>
            </td>
		</tr>
		<tr>
            <td align="center">
                <a href="https://github.com/UBTL">
                    <img src="https://avatars.githubusercontent.com/u/105142453?v=4" width="100;" alt="UBTL"/>
                    <br />
                    <sub><b>Uncle Bane</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/SlashScreen">
                    <img src="https://avatars.githubusercontent.com/u/12375239?v=4" width="100;" alt="SlashScreen"/>
                    <br />
                    <sub><b>Slashscreen</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/jayrulez">
                    <img src="https://avatars.githubusercontent.com/u/78807?v=4" width="100;" alt="jayrulez"/>
                    <br />
                    <sub><b>Robert Campbell</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/japsuu">
                    <img src="https://avatars.githubusercontent.com/u/55388432?v=4" width="100;" alt="japsuu"/>
                    <br />
                    <sub><b>Jasper Honkasalo</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/Fauxgott">
                    <img src="https://avatars.githubusercontent.com/u/258977954?v=4" width="100;" alt="Fauxgott"/>
                    <br />
                    <sub><b>Duel</b></sub>
                </a>
            </td>
            <td align="center">
                <a href="https://github.com/CodyDream">
                    <img src="https://avatars.githubusercontent.com/u/153939536?v=4" width="100;" alt="CodyDream"/>
                    <br />
                    <sub><b>Cody Dream</b></sub>
                </a>
            </td>
		</tr>
	<tbody>
</table>
<!-- readme: collaborators,contributors -end -->

## Dependencies 📦

- [Luau](https://github.com/luau-lang/luau) - Luau Scripting & Type Checking
- [Silk.NET](https://github.com/dotnet/Silk.NET) - Windowing, Input & OpenXR Bindings
- [Jitter Physics 2](https://github.com/notgiven688/jitterphysics2) - Physics Engine
- [miniaudio](https://github.com/mackron/miniaudio) - Audio
- [Prowl.Graphite](Anthology/Graphite) - Vulkan Graphics & Renderer
- [Prowl.Motion](Anthology/Motion) - Animation
- [Prowl.Recast](Anthology/Recast) - Navigation
- [Prowl.Aperture](Anthology/Aperture) - Image Decoding
- [Prowl.Echo](Anthology/Echo) - Serialization
- [Prowl.Paper](Anthology/Paper) - UI Framework
- [Prowl.Origami](Anthology/Origami) - Component Library for Paper
- [Prowl.Quill](Anthology/Quill) - Vector Graphics & Text Rendering
- [Prowl.Scribe](Anthology/Scribe) - TrueType font parsing & glyph rasterization
- [Prowl.Scaffold](Anthology/Scaffold) - Layout Engine for Paper
- [Prowl.Quire](Anthology/Quire) - Markdown Parsing
- [Prowl.Ember](Anthology/Ember) - Script Hot Reload
- [Prowl.Rosetta](Anthology/Rosetta) - For Editor Localisation
- [Prowl.Vector](Anthology/Vector) - 64-bit Math Library
- [Prowl.Unwrapper](Anthology/Unwrapper) - UV Unwrapper
- [Prowl.Photonic](Anthology/Photonic) - Progressive Lightmapper
- [Prowl.Clay](Anthology/Clay) - Model Importing (GLTF, GLB, OBJ, FBX)

<p align="right">(<a href="#readme-top">back to top</a>)</p>

# <span align="center">📜 License 📜</span>

Distributed under the MIT License. See [LICENSE](LICENSE) for more information.

<p align="right">(<a href="#readme-top">back to top</a>)</p>

---

### Support Prowl

Prowler depends on Prowl's work. You can join the [Prowl Discord](https://discord.gg/BqnJ9Rn4sn) or support the team on [Ko-fi](https://ko-fi.com/R7B4280JI3).
