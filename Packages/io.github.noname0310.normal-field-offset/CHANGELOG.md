# Changelog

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
