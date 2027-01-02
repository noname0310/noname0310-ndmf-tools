# Mesh Field Deformers

Use **Normal Field Offset** to add space between layers of clothing. Use **Contact Deformation** to fit outer surfaces and shape the softer surface underneath. Both components operate on temporary meshes in NDMF previews and on the build copy of the avatar. The original mesh assets stay intact.

## Installation

Install `io.github.noname0310.mesh-field-deformers` from the [Noname0310 NDMF Tools VPM repository](https://noname0310.github.io/noname0310-ndmf-tools/). Starting with 0.0.3, select **Mesh Field Deformers** under its new package ID. For a local checkout, replace the previous package reference in the project manifest. Keep only one copy installed.

Requires Unity 2022.3, NDMF 1.14.8 or newer within 1.x, Unity Collections 2.1.4 and Burst 1.8.4 or newer. The editor can run the same calculations with Burst compilation disabled. Mask Texture Editor 1.3.0 or newer adds inline mask creation and painting when available. VPM also installs ALTO 0.0.37 or newer and its VRChat Avatars SDK dependency. Contact Deformation calls ALTO’s editor analysis without adding optimizer components. Avatar-wide optimization runs separately when you add those components. A Humanoid avatar, VRChat PhysBones and Modular Avatar are optional.

## Contact Deformation

1. Add **Noname > Contact Deformation** to a garment or its parent. Check the suggested body in **Inner meshes**. On creation and Reset, the component looks for a skinned surface spanning many limb joints and offers the garment's renderers as **Outer meshes**. You can replace either list, drag a hierarchy into it or use multiple inner and outer surfaces.
2. Enable NDMF Preview in the Scene view. Adjust **Contact range** and **Volume recovery**. Use **Scene preview** to inspect softness, edge influence, pressure or displacement.
3. Leave **Follow clothing toggles** and **Follow animated shapes** enabled to generate corrective animation during the build. Preview evaluates the current pose only. Check the result in Play Mode.

Expand the arrow beside a renderer to adjust its settings. A dot marks collapsed rows with overrides. The settings follow the renderer when you reorder the list.

- **Inner meshes** and **intermediate layers** have a **Softness Scale** from 0 to 2. The multiplier applies after bone hints and masks. The result is capped at 1. Start at 1 to keep the original softness distribution, or try 0.5 for a firmer lining. At 0 the mesh keeps its skinned pose and resists contact deformation. This can represent a stiff plate fixed to its bones. The solver does not simulate free rigid-body motion.
- **Outer meshes** have a **Pressure Weight** slider. A weight of 1 applies the full fit. A weight of 0 skips this renderer, including its corrective animations. Intermediate values fade its pull and its effect on the inner surfaces. A partial weight can retain some of an existing intersection.
- **Intermediate layers** with **Apply Pressure** enabled have a **Pressure Weight** slider on each renderer. Start at 1 for full pressure. Lower it to soften that garment's pull and its effect on layers underneath. At 0 the mesh stays in the stack as a passive layer. It retains its gap, attachment and response to garments above it. If there are no active pressure sources, the fit is skipped.

In **Deformed** preview, dragging an active **Pressure Weight**, **Contact range**, **Tension**, **Fit strength** or **Volume recovery** reuses the last solved topology and nearby contact samples. The interactive result is approximate. Releasing the control triggers a full fit, including adaptive subdivision. Large changes can move contact into a less detailed area during the drag. **Softness Scale**, **Attachment**, weights starting at zero, heatmaps and dependent fits that run in sequence update on release. Builds always solve from the authored inputs.

NDMF can refresh previews for several avatars after a single scene change. Contact Deformation reuses unchanged fits and ignores small rounding differences in bone transforms relative to the last solved pose. A new fit can take several editor updates to appear, especially when many avatars are visible.

For separate controls on the same body, add one component per garment and give them the same **Inner meshes**. Use distinct **Outer meshes**. Compatible components fit the garments independently, then share a single topology and contact solve. Overlapping contacts enforce both clearance limits. The stronger indentation determines the local response at a shared contact. Surrounding vertices follow the nearest region by surface distance relative to its recovery radius.

The largest enabled extra triangle budget is shared across the group. Each garment requests detail using its own refinement settings. Adjusting one garment can redistribute the budget and change the tessellation of another after release. For a joint solve, match the radial direction, animated shape sampling and **Ignore collapsed inner faces** settings. A repeated garment, different inner mesh set, incompatible axes or samples, or a dependency between layers of clothing keeps the affected fits in hierarchy order. Use different renderers on each side, on the same avatar. Contact requires triangle meshes and an invertible skinning transform.

### Surface followers

Expand an inner, intermediate or outer renderer and use **Surface Followers → Add renderer or drop here** to attach a skinned detail such as a decal, raised embroidery or a patch. Drop several renderers together or add them individually. Assign each follower to one source and leave it out of the contact lists on that component.

The binding uses the closest triangle on the refined setup surface. Each vertex keeps its original offset from its anchor, including any intentional gap. The offset turns with the surface. Neighboring triangles share the rotation across connected edges. The detail follows the contact result without exerting pressure, taking a share of the triangle budget or adding a visibility switch. Use an intermediate layer when the item should take part in collisions.

Keep existing shape sync for body customization. The build adds only the contact correction to the follower and shares the source's animation controls. **Adjust bone weights** also applies to compatible bones on followers. Independent bone motion and animated poses between samples can change the gap. The binding does not repair existing intersections or keep a minimum distance from other surfaces.

### Layered clothing

For tights under an outfit, put the body in **Inner meshes**, click **Add intermediate layer** and drop the tights into **Layer 1**. Put the garments pressing on the tights in **Outer meshes**. Add further layers from the body outward. Meshes in the same list are peers. Use separate layers to enforce their order. A partial lining affects only the areas it covers.

Each adjacent pair uses the same **Inner**, **Gap** and **Outer** slider as a single garment. The **Outer** value on one row is the **Inner** value on the next. Moving a shared endpoint shifts the neighboring range without resizing its gap. With **Pull Outer Mesh In** off, each row shows one minimum gap slider. Empty layers do not reserve space.

**Attachment** controls how closely an intermediate layer follows movement below it. Start at 1 for tights and reduce it for a looser lining. At 0 the solver still tries to separate the surfaces. **Pull Outer Mesh In** and **Tension** control the outer garments. **Volume recovery** applies to the base. The layers share one triangle budget. Match the intermediate layers, their settings and visibility policy to share a solve across components.

Expand an intermediate renderer to **Override Attachment** for that mesh. The layer gap still applies at zero attachment.

Enable **Apply Pressure** on an intermediate layer for fitted clothing that should press into the layers below even when the outer garment is hidden. The layer uses the same fit, tension and hem settings as outer garments, with its own gap. It still receives pressure from higher layers. Meshes on the same layer do not press on each other. The option is off by default for passive linings and tights. **Attachment** only controls how closely a layer follows motion beneath it.

For inward pressure, a loose lining first uses the space above the requested gap. When it reaches the next surface, the remaining pressure travels through the stack. A close-fitting, flexible layer lets the softness of the body guide the indentation. Reducing the lining's **Softness Scale** adds resistance even when it touches the body. Use **Attachment** to change how the lining follows movement from underneath.

When two layers overlap before fitting, enable **Fix Initial Penetration** on the affected renderer in the higher intermediate layer. The selected mesh can move outward at crossings with the layer directly below it. Each sampled pose uses its own starting surfaces. Hidden or empty layers do not transfer this option to another pair. Pins, **Maximum bulge** and space under outer garments limit the correction. Leave it off for an existing fit or an intentional overlap.

With intermediate layers and **Resolve Penetration** enabled, the solver relaxes the outer pull where it would cross a layer that cannot move far enough. The garment can return as far as its original surface. Intersections already present in the original meshes may remain.

**Follow clothing toggles** also follows intermediate renderers. An animated lining can change the pressure on the body. The outer fit uses the supports that stay visible so a switch does not change the garment's fit. The solver checks nearby surfaces with compatible directions. Opposing folds, intersecting parts of the same mesh, pins, travel limits and thin triangles can leave unresolved contact. Check the final pose at tight bends.

### Fit and artistic controls

- **Contact range** measures both targets in millimeters from the original inner surface along its outward normal. Drag between the slider handles to shift the range or either handle to adjust the minimum gap. Enter precise values in **Inner**, **Gap** or **Outer**. For a 0.5 mm gap, use **0 to 0.5** to take up slack, **−2 to −1.5** to press inward or **2 to 2.5** to let the inner surface rise toward the garment. Softness, masks, pins and travel limits affect how far each surface can move.
- **Fit and contact** controls the capture range, maximum pull and indentation limit. **Pull Outer Mesh In** fits nearby fabric with an as-rigid-as-possible solver. **Tension** straightens slack spans between supports and shortens preferred edge lengths by up to 4% in the fitting region. Higher values help fabric bridge small hollows. Bending resistance and the detail radius help preserve folds. With pull disabled, the garment stays fixed. The range becomes a single **Minimum gap** slider. Use **Inner expansion** under **Fit and contact** to let the body expand toward the fixed garment. **Resolve Penetration** also corrects existing intersections within reach. Near a self-intersection it checks whether the garment is enclosed by the inner surface. A local correction moves the folded patch together, subject to pins and the indentation limit. Open surfaces, tight folds and large gaps can still leave intersections.
- **Ignore collapsed inner faces** under **Fit and contact** is on by default. Each sampled pose skips inner triangles that BlendShapes shrink below 20% of their original area or turn inside out. The check happens before skinning. The mesh keeps these triangles and their original vertex indices. Turn this off if heavily compressed geometry should still push against the garment.
- **Prevent foldovers** helps tight curves move inward without leaving a spike. Where inward motion would collapse a triangle, nearby vertices share a direction that fades back to their original directions along the surface. The solver still limits movement if the triangle would turn over during the blend. Pins and the indentation limit can leave some intersections unresolved.
- **Hems and edge pressure** controls edge and interior fit separately. Automatic mode welds matching seam vertices for adjacency, finds open boundaries and estimates rims from changes in surface orientation. Pick individual boundary loops in the Scene view or use masks on closed surfaces. Pressure falls off by distance along the surface. No UV layout is required for this step.
- **Softness and bones > Filter contact by bone weights** is on by default. It helps keep a ring on one finger from pressing on a neighbouring finger. The filter compares the weights at both contact points with the garment's nearest support. Where a garment spans several nearby branches, it also checks whether the pressure would pass through the back of the receiving surface. Intersecting triangles and unmapped rigs keep their geometric contact tests. When several nearby triangles could support a point, the filter favors compatible joint weights. Both the preview and the build use Modular Avatar's Merge Armature mappings when available. Turn this off for intentional pressure across branches. **Adjust bone weights** controls skinning separately.
- **Relax PhysBone trim** is on by default. It reduces pressure on simulated parts of outer and intermediate garments, such as loose ribbons. Pressure returns gradually near rigid fabric. Loose trim on the same outer renderer follows the movement of its attachment. Minimum gap and penetration checks still apply. Bones shared with the innermost mesh are excluded. Turn this off for fitted garments that use their own PhysBones. This setting is independent of **Treat PhysBone regions as soft**.
- **Volume and direction** redistributes a fraction of the displaced volume near each compressed patch. The recovery curve sets the bulge profile. Use a bone axis or a Transform's local Z direction to bias recovery. This is an approximation subject to clearance, pin and displacement limits.
- **Contact smoothing** softens displacement and shading changes on the inner surface. **Recovery distance** sets the physical scale of the smoothing neighborhood. Distance and surface area determine how much each vertex contributes across different subdivision densities. Each correction rotates the authored normals and tangents relative to the sampled BlendShape pose. Only vertices on changed faces and their smooth seam copies are affected.
- **Softness and bones** can protect Humanoid elbows and knees and soften regions influenced by VRChat PhysBones. Both hints are optional. On a generic rig use base softness, soft and rigid bone lists and masks. Bone controls can include descendants and use a weight curve. Rigid regions resist compression. Use a full pin to lock a point.
- **Masks and pins** apply in list order. Supply a box, sphere, capsule or texture channel. A texture reads UV0 on the selected material slot. White applies the operation and black leaves the current value alone. Use **Invert** to reverse this. The same vertex on several slots receives the change wherever that vertex is used.
  With **Gizmos** enabled in the Scene view, select the deformer or its **Center** Transform to see the shape. Cyan outlines mark masks and amber outlines mark pins. The second outline marks the end of the feather band. **Invert** swaps the bright and faint outlines. The center's rotation and scale apply to both outlines. For spheres and capsules, X sets the diameter. Capsule height uses Y and includes both caps.
- **Geometry and animation** prioritizes soft areas, large displacement changes and contact rims across the shared extra triangle budget. **Rim width** controls how quickly subdivision density decreases along the surface. Each pass pairs compatible triangles within a submesh and carries known child diagonals into the next pass. Ambiguous and transition faces can keep triangle splits. Subdivision appends vertices and preserves existing vertex numbers. Effects with per-vertex lookup tables must refresh their data during the build after the mesh changes. Disable subdivision for fixed tables, topology-dependent effects or cloth constraints that cannot be rebuilt.

### Build behavior and limits

In the NDMF preview menu, **Contact Deformation · Vertex data textures** updates temporary material copies for verified vertex lookup tables. The preview checks the vertex count, size vector (width, height and their reciprocals), an exact row-major position stream within texture precision, and optional normal and tangent frames. It requires readable, point-filtered RGBAFloat or RGBAHalf textures with clamp addressing, one mip level and empty padding. Unrecognized layouts pass through unchanged. The tables use the full solve and stay fixed during interactive dragging. The material's own build pipeline remains responsible for baking its data.

Contact runs in two steps during the NDMF Transforming phase. After Normal Field Offset, it records selected boundaries and prepares one level of subdivision in the setup pose. After Modular Avatar, it resolves the surviving boundaries, spends the remaining triangle budget on contact across animation samples and computes the final deformation. The Scene preview evaluates the current pose on the incoming preview meshes. Its subdivision can differ from a build that samples several poses.

Repeated builds in the same editor session can reuse solved motion for matching surfaces, contact constraints and settings. The build log reports the number of cached solves. Each build still evaluates visibility, generates animation bindings and computes shading for its own meshes. The cache uses up to 192 MiB of editor memory for motion data and clears on domain reload. Scene preview uses its own interactive calculation.

Contact Deformation previews use the renderer state supplied by NDMF, including visibility changes from earlier preview filters. A visible **EditorOnly** mesh can participate in the preview. Disable the renderer or deactivate its GameObject to preview the fit without it. Builds always skip EditorOnly objects and their descendants. **Follow clothing toggles** controls animation tracking during the build.

With Modular Avatar 1.18 or newer, faces targeted by Shape Changer deletion wait until the cut is resolved. Mesh Cutter defers the entire target renderer. With Avatar Optimizer 1.8 or newer, the removal API checks the original and proposed triangles. Subdivision skips edges that would change the predicted removal result or exceed the active skinning influence limit. A fully removed surface contributes no contact in that pose. A collapsed bone only blocks a correction if a vertex that must move has a singular skinning transform.

The solver uses the posed surfaces, a triangle hierarchy and projected triangle intersections. It minimizes weighted displacement and edge strain subject to linearized contact constraints. Corrections are converted back through skinning. No runtime physics script is installed.

Contact Deformation rotates authored normals and tangents only at the corners of deformed faces and their smooth UV splits. A stationary corner can need a new normal when its face tilts. Unaffected vertices retain their shading and receive zero normal and tangent deltas in generated BlendShapes. Hard edges and surfaces that meet at only one point stay separate.

Animation analysis reads the virtual FX controller, or the root Animator on generic avatars. It considers garment renderer enable curves, ancestor activation and body or garment BlendShape curves, including hand-authored animation and generated sync curves available at this stage. Matching channels share samples. The build coalesces corrections that share a weight on the same renderer and folds unconditional offsets into the mesh. Existing clips can drive a correction in the same frame, including a shared base pose with separate hide overrides. Other corrections use internal Animator floats and may follow a switch one frame later. Identical gates share a state machine where Write Defaults permits it. No synced expression parameters are added.

**Adjust bone weights** is on by default. A surface that slides along itself samples its original neighboring triangles. Close layers also interpolate shared bone influences from the fitted surface below them. When the bone filter is enabled, a tight lining can follow the same joints even if its normals face inward. The adjustment fades at loose edges and respects pins. It keeps each renderer's bone palette and only exchanges weight between bones whose skinning transforms agree in the setup pose. Ambiguous bindings and changes that exceed the influence limit are skipped. Each renderer has one set of weights for all poses. This reduces sliding during motion but cannot guarantee clearance for every rotation, scale or cloth animation.

**Geometry and animation > Protect clearance in motion** is on by default, including on existing components. It uses **Adjust bone weights** and **Filter contact by bone weights**. At setup, it checks how much space a fitted garment could lose when a shared PhysBone, a constraint target or a bone listed under Soft Bones moves. It samples triangle interiors, edges and vertices on both surfaces. Where the fit makes contact less reliable, it can retain more of the original weights and reduce inward pull by up to 0.66 mm. Pins and the previous corrections for embedded vertices are respected.

Check the result in motion, especially on tight folds. The estimate uses the setup geometry and the same weight corrections for all poses. Extreme compression or an animated change in surface shape can still cause clipping. Disable **Protect clearance in motion** to compare with the previous fit.

Enable **Geometry and animation > Stabilize narrow gaps** if fabric gets pinched between two surfaces when their bones move. This option requires **Adjust bone weights** and **Filter contact by bone weights**. A loose panel spanning two moving bones keeps more of its original weight split where only one side can be sampled. Close-fitting sections still follow the surface underneath.

Where two surfaces can close on a garment, stabilization shifts some influence to a common ancestor already weighted on each affected vertex. It checks the fitted layers in both directions and limits changes where the other layer cannot follow. Humanoid joint protection excludes mapped joints such as fingers from this transfer. Use a pin to protect areas that must keep their original motion.

**Stabilize narrow gaps** is off by default. A fit that improves under compression can clip more when you pull one side, twist a joint or change its scale. The body also keeps the adjusted weights when the garment is hidden. Check those poses with each outfit and inspect thin layers separately.

**Samples per direction** controls evenly spaced samples across the animation range relative to the setup pose. Animated multi-frame BlendShapes also include the frame weights stored in the mesh, even at the lowest setting. Linked meshes contribute their own frame weights in the shared input range. Each distinct pose can add build time.

Corrections for the same renderer, input, direction and visibility conditions share a multi-frame BlendShape. A frame that returns to the setup surface resets the correction, so a peak in the middle still works when the final frame is empty. Unchanged face projections and pressure patches can reuse the setup solve. Moving faces invalidate both their old and new regions, and layer clearance is checked again.

Contact Deformation checks pairs of garment switches on simple, full-weight FX layers with instantaneous transitions. It keeps joint corrections when transitions take time or the controller cannot establish mutual exclusion. Contact patches on different garments can interact through a shared lining or a permanently present garment. A joint correction stores the difference between the combined fit and the sum of the individual fits.

**Correction tolerance (mm)** defaults to 0.05. It limits the sum of omitted interaction displacements per vertex in the sampled world pose. Normal and tangent changes have an additional limit of 0.01745 in mesh space. Independent effects are retained. Use zero to disable this reduction. Components sharing a solve use the lowest tolerance in the group.

Independent shape inputs combine additively. Multi-axis nonlinear interactions, arbitrary bone motion, later controller edits, mesh swaps, incompatible masks and animation driven by external scripts can require manual tuning. More than four simultaneously overlapping independent switches use an approximation. Use separate components for more than 30 independent switches.

The solver targets close, roughly aligned layers. Severe penetrations, conflicting pins, sparse triangles, opposite surfaces close together or extreme poses can still intersect. Check the residual warning and inspect the mesh in motion. The reported residual measures the linearized constraints at sampled poses.

## Normal Field Offset

1. Add **Noname > Normal Field Offset** to the garment's Skinned Mesh Renderer.
2. Assign a different renderer on the avatar as **Target Body**.
3. Set **Offset (m)**. The default adds 2 mm along the interpolated body normal. A negative value pulls inward. **Max Distance (m)** of zero gives unlimited reach. A positive limit fades the effect over the last 20% by default.
4. Expand **Artist controls** for a distance curve, a blend toward garment normals, extra signed offset around hems, bone inclusion and protection lists, and masks. You can leave the main offset at zero to move only the selected edges.
5. Inspect the result in NDMF Preview. Add a component per garment renderer.

NDMF Preview shares a normal field among garments with the same target. Adjusting **Offset** reuses the sampled directions and distances while the surfaces and **Max Distance** stay the same. If the target pose changes, the preview updates all garments that use it. A hidden body can still provide the field. Builds calculate the offsets from the build pose independently of the preview.

The offset samples the intact target before Modular Avatar mesh deletion. It adds a displacement to the current position. It does not enforce a minimum gap. Existing normals, tangents, skin weights, submeshes and relative BlendShape frames are preserved. Small offsets work best where the closest surface changes, for example near the armpit. With both tools on the same garment, Contact Deformation evaluates the offset result.

## Validation

Run `Noname.MeshFieldDeformers.Tests` in Unity Test Runner's EditMode. The [source repository](https://github.com/noname0310/noname0310-ndmf-tools) describes how to enable package tests. These cover skinning, edge controls, masks, contact, animation, local subdivision and preservation of input assets.

The original Normal Field Offset preview and build integration draws on Modular Avatar's `MeshDeleterPreview` and `RemoveVertexColorPass`, NDMF's `IRenderFilter` and Unity's [SkinnedMeshRenderer.BakeMesh](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/SkinnedMeshRenderer.BakeMesh.html).

## License

Licensed under MIT OR Apache-2.0, at your option. See [LICENSE.md](LICENSE.md).
