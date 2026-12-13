# Mesh Field Deformers

Use **Normal Field Offset** to add space between layers of clothing. Use **Contact Deformation** to fit outer surfaces and shape the softer surface underneath. Both components operate on temporary meshes in NDMF previews and on the build copy of the avatar. The original mesh assets stay intact.

## Installation

Install `io.github.noname0310.normal-field-offset` from the [Noname0310 NDMF Tools VPM repository](https://noname0310.github.io/noname0310-ndmf-tools/). The package ID and existing Normal Field Offset components are unchanged.

Requires Unity 2022.3, NDMF 1.14.8 or newer within 1.x, Unity Collections 2.1.4 and Burst 1.8.4 or newer. The editor can run the same calculations with Burst compilation disabled. Mask Texture Editor 1.3.0 or newer adds inline mask creation and painting when available. A Humanoid avatar, VRChat PhysBones, Modular Avatar and ALTO are all optional.

## Contact Deformation

1. Add **Noname > Contact Deformation** to a garment or its parent. Check the suggested body in **Inner meshes**. On creation and Reset, the component looks for a skinned surface spanning many limb joints and offers the garment's renderers as **Outer meshes**. You can replace either list, drag a hierarchy into it or use multiple inner and outer surfaces.
2. Enable NDMF Preview in the Scene view. Adjust **Contact range** and **Volume recovery**. Use **Scene preview** to inspect softness, edge influence, pressure or displacement.
3. Leave **Follow clothing toggles** and **Follow animated shapes** enabled to generate corrective animation during the build. Preview evaluates the current pose only. Check the result in Play Mode.

In **Deformed** preview, dragging **Contact range**, **Tension**, **Fit strength** or **Volume recovery** reuses the last solved topology and nearby contact samples. The interactive result is approximate. Releasing the control triggers a full fit, including adaptive subdivision. Large changes can move contact into a less detailed area during the drag. Heatmaps and dependent fits that run in sequence update on release. Builds always solve from the authored inputs.

For separate controls on the same body, add one component per garment and give them the same **Inner meshes**. Use distinct **Outer meshes**. Compatible components fit the garments independently, then share a single topology and contact solve. Overlapping contacts enforce both clearance limits. The stronger indentation determines the local response at a shared contact. Surrounding vertices follow the nearest region by surface distance relative to its recovery radius.

The largest enabled extra triangle budget is shared across the group. Each garment requests detail using its own refinement settings. Adjusting one garment can redistribute the budget and change the tessellation of another after release. Use the same radial direction setting and animated shape sampling policy for a joint solve. A repeated garment, different inner mesh set, incompatible axes or samples, or a dependency between layers of clothing keeps the affected fits in hierarchy order. Use different renderers on each side, on the same avatar. Contact requires triangle meshes and an invertible skinning transform.

### Fit and artistic controls

- **Contact range** measures both targets in millimeters from the original inner surface along its outward normal. Drag between the slider handles to shift the range or either handle to adjust the minimum gap. Enter precise values in **Inner**, **Gap** or **Outer**. For a 0.5 mm gap, use **0 to 0.5** to take up slack, **−2 to −1.5** to press inward or **2 to 2.5** to let the inner surface rise toward the garment. Softness, masks, pins and travel limits affect how far each surface can move.
- **Fit and contact** controls the capture range, maximum pull and indentation limit. **Pull Outer Mesh In** fits nearby fabric with an as-rigid-as-possible solver. **Tension** shortens the preferred edge lengths by up to 4% in the fitting region. Bending resistance and the detail radius help preserve folds and unsupported spans. With pull disabled, the garment stays fixed. The range becomes a single **Minimum gap** slider. Use **Inner expansion** under **Fit and contact** to let the body expand toward the fixed garment. **Resolve Penetration** also corrects existing intersections within reach.
- **Hems and edge pressure** controls edge and interior fit separately. Automatic mode welds matching seam vertices for adjacency, finds open boundaries and estimates rims from changes in surface orientation. Pick individual boundary loops in the Scene view or use masks on closed surfaces. Pressure falls off by distance along the surface. No UV layout is required for this step.
- **Volume and direction** redistributes a fraction of the displaced volume near each compressed patch. The recovery curve sets the bulge profile. Use a bone axis or a Transform's local Z direction to bias recovery. This is an approximation subject to clearance, pin and displacement limits.
- **Contact smoothing** softens displacement and shading changes on the inner surface. **Recovery distance** sets the physical scale of the smoothing neighborhood. Distance and surface area determine how much each vertex contributes across different subdivision densities. Each correction rotates the authored normals and tangents relative to the sampled BlendShape pose. Only vertices on changed faces and their smooth seam copies are affected.
- **Softness and bones** can protect Humanoid elbows and knees and soften regions influenced by VRChat PhysBones. Both hints are optional. On a generic rig use base softness, soft and rigid bone lists and masks. Bone controls can include descendants and use a weight curve. Rigid regions resist compression. Use a full pin to lock a point.
- **Masks and pins** apply in list order. Supply a box, sphere, capsule or texture channel. A texture reads UV0 on the selected material slot. White applies the operation and black leaves the current value alone. Use **Invert** to reverse this. The same vertex on several slots receives the change wherever that vertex is used.
- **Geometry and animation** prioritizes soft areas, large displacement changes and contact rims across the shared extra triangle budget. **Rim width** controls how quickly subdivision density decreases along the surface. Each pass pairs compatible triangles within a submesh and carries known child diagonals into the next pass. Ambiguous and transition faces can keep triangle splits. Subdivision appends vertices and preserves existing vertex numbers. Effects with per-vertex lookup tables must refresh their data during the build after the mesh changes. Disable subdivision for fixed tables, topology-dependent effects or cloth constraints that cannot be rebuilt.

### Build behavior and limits

In the NDMF preview menu, **Contact Deformation · Vertex data textures** updates temporary material copies for verified vertex lookup tables. The preview checks the vertex count, size vector (width, height and their reciprocals), an exact row-major position stream within texture precision, and optional normal and tangent frames. It requires readable, point-filtered RGBAFloat or RGBAHalf textures with clamp addressing, one mip level and empty padding. Unrecognized layouts pass through unchanged. The tables use the full solve and stay fixed during interactive dragging. The material's own build pipeline remains responsible for baking its data.

Contact runs in two steps during the NDMF Transforming phase. After Normal Field Offset, it records selected boundaries and prepares one level of subdivision in the setup pose. After Modular Avatar, it resolves the surviving boundaries, spends the remaining triangle budget on contact across animation samples and computes the final deformation. The Scene preview evaluates the current pose on the incoming preview meshes. Its subdivision can differ from a build that samples several poses.

With Modular Avatar 1.18 or newer, faces targeted by Shape Changer deletion wait until the cut is resolved. Mesh Cutter defers the entire target renderer. With Avatar Optimizer 1.8 or newer, the removal API checks the original and proposed triangles. Subdivision skips edges that would change the predicted removal result or exceed the active skinning influence limit. A fully removed surface contributes no contact in that pose. A collapsed bone only blocks a correction if a vertex that must move has a singular skinning transform.

The solver uses the posed surfaces, a triangle hierarchy and projected triangle intersections. It minimizes weighted displacement and edge strain subject to linearized contact constraints. Corrections are converted back through skinning. No runtime physics script is installed.

Contact Deformation rotates authored normals and tangents only at the corners of deformed faces and their smooth UV splits. A stationary corner can need a new normal when its face tilts. Unaffected vertices retain their shading and receive zero normal and tangent deltas in generated BlendShapes. Hard edges and surfaces that meet at only one point stay separate.

Animation analysis reads the virtual FX controller, or the root Animator on generic avatars. It considers garment renderer enable curves, ancestor activation and body or garment BlendShape curves, including hand-authored animation and generated sync curves available at this stage. Matching channels share samples. Simple corrections can follow the source clips directly. Other corrections use local Animator floats, switches and one-dimensional blend trees. No synced expression parameters are added.

Samples span the authored key values relative to the setup pose. Increase **Samples per direction** for nonlinear changes. Independent inputs combine additively. Multi-axis nonlinear interactions, arbitrary bone motion, later controller edits, mesh swaps, incompatible masks and animation driven by external scripts can require manual tuning. More than four simultaneously overlapping independent switches use an approximation. Use separate components for more than 30 independent switches.

The solver targets close, roughly aligned layers. Severe penetrations, conflicting pins, sparse triangles, opposite surfaces close together or extreme poses can still intersect. Check the residual warning and inspect the mesh in motion. The reported residual measures the linearized constraints at sampled poses.

## Normal Field Offset

1. Add **Noname > Normal Field Offset** to the garment's Skinned Mesh Renderer.
2. Assign a different renderer on the avatar as **Target Body**.
3. Set **Offset (m)**. The default adds 2 mm along the interpolated body normal. A negative value pulls inward. **Max Distance (m)** of zero gives unlimited reach. A positive limit fades the effect over the last 20% by default.
4. Expand **Artist controls** for a distance curve, a blend toward garment normals, extra signed offset around hems, bone inclusion and protection lists, and masks. You can leave the main offset at zero to move only the selected edges.
5. Inspect the result in NDMF Preview. Add a component per garment renderer.

The offset samples the intact target before Modular Avatar mesh deletion. It adds a displacement to the current position. It does not enforce a minimum gap. Existing normals, tangents, skin weights, submeshes and relative BlendShape frames are preserved. Small offsets work best where the closest surface changes, for example near the armpit. With both tools on the same garment, Contact Deformation evaluates the offset result.

## Validation

Run `Noname.NormalFieldOffset.Tests` in Unity Test Runner's EditMode. The [source repository](https://github.com/noname0310/noname0310-ndmf-tools) describes how to enable package tests. These cover skinning, edge controls, masks, contact, animation, local subdivision and preservation of input assets.

The original Normal Field Offset preview and build integration draws on Modular Avatar's `MeshDeleterPreview` and `RemoveVertexColorPass`, NDMF's `IRenderFilter` and Unity's [SkinnedMeshRenderer.BakeMesh](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/SkinnedMeshRenderer.BakeMesh.html).

## License

Licensed under MIT OR Apache-2.0, at your option. See [LICENSE.md](LICENSE.md).
