# Noname0310 NDMF Tools

NDMF tools for various avatar modifications.

| Package | Purpose | Direct dependencies |
| --- | --- | --- |
| [Mesh Field Deformers](Packages/io.github.noname0310.mesh-field-deformers/README.md) | Adjust clothing offsets, fit garments and deform soft surfaces with contact corrections. | ALTO, NDMF, Unity Collections, Unity Burst |
| [BlendShape Pose Override](Packages/io.github.noname0310.blendshape-pose-override/README.md) | Replace blendshapes with poses authored in animation clips. | NDMF, Modular Avatar, VRChat Avatars SDK |
| [ALTO](Packages/io.github.noname0310.alto/README.md) | Static analysis-based optimization of avatar logic, parameters, meshes, materials and physics. | NDMF, VRChat Avatars SDK |
| [TENOR](Packages/io.github.noname0310.tenor/README.md) | Reduce texture memory and encode texture samples for shared material slots. | ALTO, NDMF, VRChat Avatars SDK, TexTransTool |
| [OSC Avatar Startup](Packages/io.github.noname0310.osc-avatar-startup/README.md) | Control object visibility while waiting for OSC, after receiving a signal and after a timeout. | NDMF, VRChat Avatars SDK |

## Development

Install the dependencies in a Unity 2022.3 avatar project using VCC. NDMF and
Modular Avatar are available from <https://vpm.nadena.dev/vpm.json>. Local UPM
references do not install `vpmDependencies`; install those dependencies with VCC
before connecting the local packages. TENOR also uses
[TexTransTool](https://vpm.rs64.net/vpm.json).

Clone this repository and reference its package folders from the host Unity
project's `Packages/manifest.json`. For the following sibling checkout layout:

```text
Projects/
  noname0310-ndmf-tools/Packages/...
  UnityProject/Packages/manifest.json
```

Add these entries to the existing `dependencies` object:

```json
"io.github.noname0310.mesh-field-deformers": "file:../../noname0310-ndmf-tools/Packages/io.github.noname0310.mesh-field-deformers",
"io.github.noname0310.blendshape-pose-override": "file:../../noname0310-ndmf-tools/Packages/io.github.noname0310.blendshape-pose-override",
"io.github.noname0310.alto": "file:../../noname0310-ndmf-tools/Packages/io.github.noname0310.alto",
"io.github.noname0310.tenor": "file:../../noname0310-ndmf-tools/Packages/io.github.noname0310.tenor",
"io.github.noname0310.osc-avatar-startup": "file:../../noname0310-ndmf-tools/Packages/io.github.noname0310.osc-avatar-startup"
```

Paths are relative to the directory containing `manifest.json`. For a different
layout, use Unity's Package Manager **Add package from disk** and select each
`package.json`. Edit the files in this repository; the host Unity project compiles
and runs them directly. Preserve all `.meta` files when moving or renaming files.
Keep a single installed copy of each package in the host project.

To expose the package tests, merge these names into the host manifest's top-level
`testables` array:

```json
"testables": [
  "io.github.noname0310.mesh-field-deformers",
  "io.github.noname0310.blendshape-pose-override",
  "io.github.noname0310.alto",
  "io.github.noname0310.tenor",
  "io.github.noname0310.osc-avatar-startup"
]
```

Run `Noname.MeshFieldDeformers.Tests`, `Noname.BlendShapePoseOverride.Tests`,
`Noname.ALTO.Tests`, `Noname.TENOR.Tests` and `Noname.OscAvatarStartup.Tests` in Unity Test Runner's EditMode.
The test assemblies require a VRChat Avatars SDK project.
With Modular Avatar installed, also run `Noname.ALTO.ModularAvatar.Tests`
to verify platform-filter integration.

The initial dependency baseline is Unity 2022.3.22f1, NDMF 1.14.8, Modular Avatar
1.18.7, VRChat Avatars SDK 3.10.5, and Unity Collections 2.1.4. Older combinations
have not been validated.

## License

Copyright (c) 2026 noname0310. Available under **MIT OR Apache-2.0**, at your option.
See [LICENSE.md](LICENSE.md), [LICENSE-MIT](LICENSE-MIT), and
[LICENSE-APACHE](LICENSE-APACHE). Each package also contains these files.
