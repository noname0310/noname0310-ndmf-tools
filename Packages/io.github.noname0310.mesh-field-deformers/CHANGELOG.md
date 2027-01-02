# Changelog

## 0.0.13

- Contact Deformation now protects clearance around moving bones by default. It checks both sides of a fitted garment and limits changes to its weights and inward pull where motion could close the gap.

## 0.0.12

- Add **Stabilize narrow gaps** to Contact Deformation. It preserves more of the original bone weight split on loose panels and limits weight changes where adjacent layers cannot follow. This option is off by default because some poses can still clip more and the adjusted weights remain active when the garment is hidden.

## 0.0.11

- Reduce clipping during motion in **Contact Deformation**. When several surfaces are close together, **Filter contact by bone weights** favors the one that follows the same joints. With **Adjust bone weights** enabled, tight linings can follow the body even where their normals face inward.
- Improve **Resolve Penetration** near folds where the inner surface intersects itself. The solver checks whether the garment is trapped inside the fold and moves the surrounding patch together, respecting pins and indentation limits.
- Speed up fitting for outfits with many clothing toggles. The solver batches contact checks and processes independent layer combinations in parallel within a memory budget.

## 0.0.10

- Fix spikes in fitted clothing when joints bend. **Contact Deformation** now accounts for bones generated to hide parts of a mesh and keeps the original weight proportions where a sample only partially matches the clothing rig.
- Add **Filter contact by bone weights** to Contact Deformation. This option is on by default and helps prevent pressure from crossing between neighbouring fingers or other separate bone branches.

## 0.0.9

- Speed up **Contact Deformation** builds for animated clothing and layered outfits. Reuse unchanged garment fits, surface data and shading inputs while preserving intermediate BlendShape frames.
- Solve independent clothing visibility combinations in parallel within a memory budget. Build logs now show how many garment fits and pressure patches were reused.

## 0.0.8

- Add **Surface Followers** to inner, intermediate and outer renderers in **Contact Deformation**. Attach skinned details such as patches or embroidery to a surface and keep their offsets as it deforms. Followers share the source's contact animation without adding pressure or using the refinement budget.
- Fix a first-build discrepancy that could change contact corrections while Burst was compiling. Each parallel contact scan now uses the same calculation method from start to finish.

## 0.0.7

- Set **Pressure Weight** independently for each outer mesh and for each renderer in an intermediate layer with **Apply Pressure** enabled. A weight of zero skips that renderer's fit and corrective animation.
- Add **Adjust bone weights**, enabled by default, to reduce sliding between close-fitting surfaces. It respects pins and each renderer's existing bone palette. Turn it off to retain the original skin weights.
- Improve **Prevent foldovers** to reduce spikes where a tight bend limits inward movement.
- Include authored intermediate frames when sampling animated BlendShapes. Compatible corrections now share a multi-frame shape, including frames that return to the setup pose.
- Preserve NaN visibility switches during fitting and identify the renderer, bone and vertex when an invalid transform affects the surface. Refresh cached previews when skinning or BlendShape clamping settings change.

## 0.0.6

- **Normal Field Offset** now reuses preview meshes when only materials change. Editing one garment updates that garment and keeps the other results. Garments sharing a target also share its surface search index.
- Changing **Offset** can reuse the previous surface samples. Editing a target mesh, pose or BlendShape updates the garments that depend on it, including garments that use a hidden body.
- **Normal Field Offset** and **Contact Deformation** now share bone tracking, pose comparisons and background scheduling. Field searches run in batches, and canceled previews leave the previous results intact.

## 0.0.5

- Reuse **Contact Deformation** preview meshes when NDMF refreshes unchanged inputs. Tiny fluctuations in constrained bones no longer trigger repeated fits. Preview updates now run in smaller steps, with pressure and layer calculations on background threads.
- Enable **Apply Pressure** on an intermediate layer to let it press on the surfaces below, even when the outer garment is hidden. This option is off by default.
- Adjust **Softness Scale** per inner or intermediate renderer. Pressure now passes through close-fitting layers according to their stiffness and the softness of the surface underneath.
- Improve **Tension** so fabric can span small hollows. Refine contact near folds and partial linings to reduce unwanted creases and gaps.
- Add **Relax PhysBone trim**, enabled by default, to ease pressure on loose ribbons and similar details while keeping them attached to nearby fabric. Turn it off for fitted garments that use their own PhysBones.

## 0.0.4

- Expand an intermediate renderer in **Contact Deformation** to adjust **Attachment** for that mesh or enable **Fix Initial Penetration**. The new correction is off by default and targets intersections with the layer directly underneath.
- Speed up contact solves with Burst and reuse unchanged triangle contacts across correction passes.
- Reuse matching solutions across builds in the same editor session. The build log reports cache hits. Each build still evaluates clothing switches, animation bindings and shading.
- Rebuild the spatial index safely when a replacement mesh has a shorter index buffer after collapsed faces were skipped.

## 0.0.3

- Install Mesh Field Deformers under its new package ID, `io.github.noname0310.mesh-field-deformers`. VPM installs ALTO 0.0.37 or later for animation analysis. No optimizer component is required.
- Add ordered clothing layers with individual gaps and attachment controls. Set the fitting strength for each outer mesh and relax excessive pull when a constrained lining blocks it.
- Write eligible corrections into the source animation clips so clothing and contact change in the same frame. Share compatible fallback layers and skip mutually exclusive garment and body poses.
- Reuse unchanged contact projections and pressure patches across poses. Control the accumulated error from omitted interaction shapes with **Correction tolerance (mm)**.
- Keep the original skinned input stable across samples and solve in the visible pose for mesh sections hidden by NaN scale switches.
- Ignore collapsed or inverted inner faces by default and localize foldover prevention. Keep checking the body when the last animated lining disappears.
- Show mask volumes and feather boundaries in the Scene view. Respect renderer visibility in previews, including visible EditorOnly meshes.

## 0.0.2

- **Normal Field Offset** is now part of **Mesh Field Deformers**. The package ID and existing component references stay the same.
- Add **Contact Deformation** to fit clothing, indent soft surfaces and redistribute displaced volume. Use garment tension, hem pressure, bone influences, masks and pins to control the fit.
- Give garments separate settings on the same body. Compatible components share a contact solve and an adaptive triangle budget, and generate corrective BlendShapes for clothing toggles and animated body shapes.
- Refine contact regions with adaptive subdivision. Preserve original vertex numbers, respect mesh cuts and update local normals and tangents across smooth seams.
- Preview adjustments interactively while dragging and recompute the full fit on release. Fixed garments use one minimum gap slider. Recognized vertex data textures update on temporary preview materials.
- Add distance curves, edge offsets, garment normal blending, bone weights and masks to **Normal Field Offset**.
- Use Unity Burst for spatial queries, fitting, contact constraints and shading.

## 0.0.1

- Initial standalone package for NDMF clothing offsets based on a target body's normal field.
- Includes build processing, Scene previews, distance limits, and EditMode tests.
- Preserves script GUIDs and serialized component settings from the original Assets-based version.
