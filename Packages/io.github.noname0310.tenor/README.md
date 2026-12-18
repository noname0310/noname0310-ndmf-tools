# TENOR — Texture Encoding N Optimization for avataR

TENOR reduces texture memory and helps ALTO combine material slots on VRChat
avatars. It evaluates the images used by the built avatar, including textures
created by other build tools. The original materials, textures and meshes stay
editable.

## Setup

1. Use a Unity 2022.3 avatar project with the VRChat Avatars SDK, NDMF,
   [ALTO](../io.github.noname0310.alto/README.md) and
   [TexTransTool](https://vpm.rs64.net/vpm.json).
2. Right-click the avatar root and choose **Noname > Install TENOR**.
   You can also enable **TENOR Texture Optimizer** in the ALTO Installer.
   Both commands use the same linked **TextureOptimizationSettings** prefab.
3. Choose a **Quality Preset** and add any textures that must keep their
   original data to **Exclude Textures**. Review both profiles in the prefab.
4. For fewer slots, enable **Merge Compatible Materials** on **ALTO Trace
   And Optimize Materials** and **Pack Textures in Merged Draws** on TENOR.
   You can use texture optimization on its own without installing ALTO
   settings on your avatar.
5. Inspect a build at several viewing distances and with custom shaders
   both allowed and blocked.

## Settings and filters

Every Texture Optimizer has the same controls. **ALTO Optimization Platform
Filter** selects which builds use them. The prefab contains two examples.
**PC** enables texture packing for merged draws. **Mobile** covers Android
and iOS and enables **Create Standalone Atlas** on a standalone install.
Both use **Balanced**. You can rename the objects or change their filters.

Open **Quality Settings** to inspect a preset's resolution targets, error
limits, scoring weights and standalone atlas settings. Editing a value
switches the preset to **Custom** and keeps the other values. Choosing a
named preset restores its whole set of values. **Maximum Atlas Pages**
is independent of the preset. The supplied Mobile profile uses one page
and the PC profile uses up to two when an atlas is requested.

To share one configuration across targets, add **TENOR Texture Optimizer**
to the avatar root without a filter. **Scope Root** defaults to the
component's subtree. The installer assigns the avatar root explicitly.
Use one active optimizer per target. The inspector reports overlapping
settings and links to an active ALTO Material Atlas.

Texture encoders select formats supported by the destination. Generating
shader sampling code requires the ALTO Windows Direct3D backend. A filter
can restrict the whole configuration to the builds you want.

## Base color atlas

**Create Standalone Atlas** replaces the materials in scope with copies of a
**Reference Material**. It packs surviving UV islands and transfers the base
texture. Other surface features come from the reference. This can change
the appearance of the avatar. Check the reference shader before enabling it.
The standalone template includes a VRChat Mobile Toon Standard reference.

The **Advanced** settings separate material conversion from UV packing.
Both timings use the triangles left after mesh reduction.

- **Before Generators** applies the reference shader early. This keeps
  inputs available when another tool removes unsupported shaders. It can
  change what shader-dependent generators see. Use the whole avatar for
  material swap animations. A shared material outside the selected scope
  can prevent this conversion.
- **After Generators** lets other tools see the original shader. It cannot
  recover a material that an earlier tool has removed.
- **Replace Covered Atlases** lets TENOR take over an existing TexTransTool
  UV0 atlas when every consumer and material is eligible. A shared or
  excluded consumer can keep the original atlas in place.

The standalone **Mobile** profile uses **Before Generators** and enables
**Replace Covered Atlases**. A component added by hand uses **After
Generators** and leaves existing atlases in place. An explicit ALTO
atlas always keeps its own settings.

| Quality Preset | Maximum standalone page size | Compression | Small Detail Loss Limit |
| --- | ---: | --- | ---: |
| High | 4096 × 4096 | High | 0.10 |
| Balanced | 2048 × 2048 | Normal | 0.16 |
| Compact | 1024 × 1024 | Low | 0.20 |

The limits apply to the whole selection. TENOR plans this atlas after ALTO
finishes geometry reduction. Only triangles left in the index buffers count.
A deleted island, an unused vertex or an empty slot reserves no space.

1. TENOR checks detail and alpha edges in the regions sampled by surviving
   UV0 charts. Uses of the same image share one preferred mip level.
2. TENOR tries to fit those levels on one or more pages, keeping detail
   ahead of reducing page count. Pages can be rectangular. TENOR favors
   grouping surfaces with compatible texture filters and surfaces that
   tend to be visible together.
3. If those levels exceed the page budget, TENOR compares the detail
   lost per pixel saved by selecting coarser mips. A second layout takes
   into account the surface area of the remaining triangles. This helps
   a large surface keep detail when a small accessory repeats its image
   many times. The estimate uses the reference pose and includes covered
   surfaces. It does not predict the camera position or future poses.
   TENOR checks the actual layout after each change and restores detail
   when space allows. It accepts the alternative only if the estimated
   total error decreases without raising the largest affected error,
   page count or compressed block count.
4. TENOR copies texels at integer offsets and can rotate a chart by 90°.
   It preserves fractional UV positions inside each chart, fills borders
   using the original wrap modes and compresses each finished page once.
   Compatible source blocks can be copied directly when aligned.
   A disconnected chart can use a single UV to color a whole surface.
   When reducing its image or changing formats, TENOR tries to keep the
   four original texels at that point in unused blocks on the same page.
   Each texel gets its own block so the encoder cannot mix the four
   colors. The original UV fractions still control filtering. A dedicated
   page or a page without enough spare blocks keeps the selected mip for
   that chart.
   For a format change at half or quarter resolution, TENOR can refine
   opaque BC1 or BC3 colors on that same grid. It compares the stored mip
   with the linear average of the corresponding original texels and keeps
   the mip when the colors differ by two RGB565 endpoint steps or more.
   This estimate can change close and distant views differently. It never
   changes alpha before encoding or resizes the selected grid.

A shared page keeps filter mode, anisotropy and mip bias wherever its
inputs agree. Conflicting fields use the page defaults and appear in the
build report. A repeating texture can use a dedicated page with its
hardware wrap modes. A triangle can then cross a repeat boundary without
being split or having its vertex coordinates wrapped individually.

Integer placement avoids a second resize. Selecting a smaller mip,
compressing a texture and filtering between charts at a distance can still
change the result. Where the original mip no longer aligns, coarse levels
use the covered texels of the previous level. When a pixel layout is
unavailable, TENOR falls back to TexTransTool's standard packing.

On repeated builds, ALTO can reuse the encoded blocks of an identical page.
The cache checks every mip, the color space, output format and build
environment. Each build reapplies source blocks and sampling settings.

For a page that uses one texture with unchanged UVs, TENOR can keep a
compatible streamed original when the new texture would cost just as
much or more. The reference material still applies.

### Working with ALTO Material Atlas

When both components cover the selected renderers, **ALTO Material Atlas**
still controls the reference material, conversion timing, groups, mapping,
size, padding and compression. TENOR can plan the pages for an explicit
atlas even when **Create Standalone Atlas** is off. This is how the ALTO
Installer configures the two components. In Advanced mode, use **Materials**
to set **Maximum Atlas Pages** for a new installation.

TENOR takes over a complete layout when each group uses a single sRGB
mapping with a white fallback, mipmaps and no manual resolution priorities.
An explicit atlas chain, unsupported mapping or incompatible scope keeps
ALTO's own layout. A failed layout falls back as a unit. Every active group
needs at least one page. A budget smaller than the number of groups cannot
combine distinct reference materials. The build reports the extra pages.

**Exclude Textures** applies to TENOR's individual encoding and sharing
passes. If a preceding tool registers a replacement material with NDMF,
the same property stays protected even when it points to a new image.
An explicit conversion can still bake the property into an atlas. Set the
atlas scope and exclusions separately.

## How selection works

The optimizer runs after renderer and material processing. ALTO supplies
the final texture references, animation writers, shader reads and render
state. TENOR compares a texture against smaller copies of its authored mip
chain and supported block formats. An 8×8 frequency and edge analysis guides
the search. Candidates must also pass checks for reconstruction error,
isolated features, alpha coverage and data or normal map changes. A source
shared by several materials is evaluated against all its uses.

**Main Texture Minimum** and **Other Texture Minimum** set the shortest
allowed length of the longer side when optimizing individual textures.
For example, a 1024-pixel minimum allows a 2048 × 512 image to shrink to
1024 × 256. A 512 × 512 original stays at its existing size. Format
changes and shared encodings can still save memory at that resolution.
Fallback images have their own size limit.

**Advanced → Require Proven Texture Sampling** controls how TENOR handles
incomplete shader information. By default, TENOR can infer ordinary surface
images from the importer, texture flags, color space, sampled channels and
pixel distribution. When a read is uncertain, every uncertain slot needs
evidence from shader metadata or an assigned texture rule preset.
Normals use an angular error metric. If a change in direction covers a
large part of the surface across consecutive discarded mips, TENOR keeps
more detail. **High** can also keep a single level when both the affected
area and the angular error are large at the projected texel size.

For small marks such as freckles, TENOR measures the contrast that would
be lost against a quiet background. The comparison uses the original
texels, including across repeat seams, and checks the surrounding pattern
at several distances. A small mark can veto a resize even when the average
error for the whole image is low. **Small Detail Loss Limit** sets the
maximum score for this check. A lower value protects more detail. Set it
to 1 to disable this check. A forced atlas budget can still reduce detail.

Masks check boundary loss separately in each channel. A color rule can
distinguish grayscale artwork from a mask when every reader agrees and
uses RGB. Single-channel and nearly binary signals retain mask checks.
Colors retain alpha coverage tests at the thresholds used by their
materials. TENOR accounts for every consumer when multiple materials
share an image.

Inference only permits reducing resolution while keeping the sampling state
and native GPU format. A generated shader may hide how it reads its inputs.
Turn on **Require Proven Texture Sampling** for avatars with custom data
encoded in surface maps, or exclude those images explicitly. Point sampling,
detected integer loads, dimension reads, variable mip selection and external
resource references prevent inferred resizing. A fixed level-zero sample can
use the reduced image when TENOR verifies the level for every consumer.
Detected geometry-stage reads protect the image even if another pass uses it
as a color map. Shader rewriting and packing always require independent checks.

## Texture rule presets

**Advanced → Texture Rule Presets** contains two independent assets,
**Poiyomi** and **lilToon**. Keep, remove or add entries per optimizer.
Create custom assets in your project so package updates keep your changes.
Clearing the list disables preset hints. General data protections, shader
metadata and sampling checks still apply. **Require Proven Texture Sampling**
disables inferred resizing and mesh density hints. Rules marked **Preserve**
still apply.

To share rules for another shader family, use these steps.

1. Choose **Assets > Create > TENOR > Texture Rules**. Save the new asset
   in your project or your own package.
2. Select an **Example Shader** to search its declared properties. Only the
   selected names are saved, so the preset can be shared on its own.
3. Use **Add Requirement** to choose identifying properties. A shader must
   declare every property in **Required Properties** with the same spelling
   and case. Leave the list empty for rules that apply to every shader.
4. Use **Add Texture Rule** for a 2D slot. New entries default to **Preserve**.
   Choose **Color**, **Normal** or **Mask** for ordinary surface textures.
   Use **Blend Weight** for continuous mixing such as a MatCap intensity
   map. Use **Mask** if a value switches a feature at a threshold or
   controls several unrelated features. Leave data tables, animated
   vertex positions and lookup textures protected.
5. Drag the new asset into **Texture Rule Presets** on each intended optimizer.
   Check the result at several viewing distances and with all relevant toggles.

**Property Name** uses the exact identifier. **Property Words** and
**Texture Words** match complete words, ignoring case and separators.
**Property Ending** also ignores trailing numbers and texture suffixes.
Use exact names for narrow rules. Overlapping presets combine in any order.
A **Preserve** match in one slot protects the entire texture within TENOR's
texture encoder and material packing. ALTO also checks each slot before
sharing identical images or changing their storage. For example, a protected
lookup texture and an ordinary color map can contain the same pixels and
still need separate identities. Conflicting hints for an uncertain slot
prevent inference. Hints cannot override a known unsafe read. The base
color atlas and other build tools have separate selection settings.

A value changing from 0.49 to 0.51 can switch a binary mask and barely
change a blend. If every reader declares **Blend Weight** and the signal
is not nearly binary, TENOR also considers the maximum change in the
sampled coefficient. Alpha coverage, small features and the existing
image error limits still apply. Any other use keeps the midpoint check.

For a sparse **Blend Weight** mask, TENOR can also try adjusting the colors
in the first retained BC1 mip during the build. This requires verified
filtered sampling by every reader, Repeat on both axes and zero mip bias
in a linear Windows D3D11 project. It measures the decoded weights, both
at texel centers and at offsets between them. An energy check on each
channel limits changes to both dark and bright features. If the image
fails, TENOR discards this candidate. No shader change is required.

### Normal scale

An exact **Property Name** rule for a **Normal** map can name the float
that scales its decoded X and Y before the shader reconstructs Z. Leave
**Normal Scale** empty for other decoding methods. For example, a shader
can use `_FabricNormal` with strength `_FabricStrength`. Declare both the
shader signature and the UV0 mapping for the texture.

For a verified Windows DXT5 or BC5 normal map, TENOR can check one
half-resolution candidate at the strength used by the material. All
readers must agree on the same fixed magnitude. Animated or missing
values cancel this check. It cannot compound a UV density allowance
or discount more than 20% of the unit-strength risk.

### Mesh UV0 groups

When every consumer has a known mapping, TENOR can estimate
the size of a texel on the surface. Renderer and slot property blocks only
invalidate the estimate if they override a relevant input. Animated mesh
assignments or UV scales invalidate it too. For inferred surface reads,
the estimate can only inform fine detail checks. The search limit and
overall error budget stay at their original values.

This optional section lets a preset describe how a shader projects a texture
onto a mesh. Leave it empty for screen-space, procedural, triplanar or unknown
coordinates. A MatCap lookup uses a view direction. Its blend mask may still
use UV0.

- Add exact texture property names under **Slots**. Each slot needs a
  matching surface rule in this preset and a nonempty shader signature.
- If a shader first applies another texture's tiling or an XY scale vector,
  enter its property name under **Shared Tiling**. A slot's own tiling
  is counted once. Missing or animated transforms disable the estimate.
- Under **Require Zero**, list numeric properties that must stay at zero
  for UV0 to apply, such as a UV set selector. A missing, animated or nonzero
  control disables the estimate.

For example, a fabric shader might sample `_Fabric` using UV0 and
`_WeaveMask` using the same coordinates followed by its own tiling. Give
both slots a surface rule and put them in one group with `_Fabric` as
**Shared Tiling**. If `_UsePlanar` switches to a different mapping, add
it to **Require Zero**.

TENOR estimates how much surface one texel covers from triangle areas and
UV stretch in the build pose. It checks each reader, including material
swaps. An unknown reader or incompatible group cancels the estimate for
the whole image. The quality presets use reference densities of 1,600
pixels per meter for High, 640 for Balanced and 400 for Compact. This
affects fine detail on dense surfaces. For high-frequency color and mask
images, TENOR requires a full mip of spare resolution before relaxing the
detail limit. The checks for small marks,
cutout coverage and errors in retained mips still apply. Review the result
at close range, especially for geometry that can stretch significantly.

## Cutout edges

If halving a BC3 color texture loses part of a cutout, TENOR can try
refitting the alpha of the new top mip. This search keeps the RGB blocks
and all smaller mips intact. TENOR checks the hardware result at texel
centers and seven subpixel offsets. The original error limits still apply.
Check fine details such as lace at a few distances after building.

This candidate requires a Windows build in a linear Direct3D 11 editor.
Every consumer must use filtered sampling of the primary color texture,
declare the TransparentCutout render type, and share one fixed cutoff.
The search supports bilinear repeat textures up to 4096 pixels per side
with no mip bias. Inferred reads and animated cutoffs disable it.

## Single-channel compression

On Windows a proven single-channel mask can use a smaller native block
format. A linear red channel also has a BC4 candidate. The encoder checks
both palettes and measures the actual hardware decode for every authored mip.
When resolution reduction is allowed, TENOR also tries encoding the chosen
mip chain directly from the original. Each retained mip must pass the block
error checks. The original image remains available if the result exceeds
the error budget.

If all shaders read the same single red, green or blue channel, TENOR can
also fit native BC1 blocks to that channel on a Direct3D 11 editor for
Windows builds. This keeps the original resolution, authored mip levels
and hardware sampling. No second texture or shader change is required.
The optimizer verifies the decoded texture on the GPU before selecting it.

For crunched BC1 or BC3 images, recompressing retained mip levels can
shift a threshold. TENOR can refit the block endpoints on small levels
and checks the decoded result again. This changes only the candidate
copy used during the build.

## Texture sharing

TENOR and ALTO work together in three steps.

1. **Share Across Materials** searches all eligible images in scope.
   It can reuse identical data or combine disjoint channel reads while keeping
   each shader's sampling code intact. With **Optimize Individual Textures** off, this
   step requires exact sharing. ALTO checks whether any newly identical
   materials can now share a slot.
2. **Pack Textures in Merged Draws** lets compatible slots share a draw.
   Each material can still have its own sampling coordinates and texture
   selection. A merge can succeed even if two images need separate bindings.
   With **Minimize Material Slots**, TENOR can pack just the compatible
   images for a property. Other rows keep their native textures or the
   shader's default. Repeated images share a binding.
3. **Allow Shader Changes Across Draws** is optional and off by default.
   It searches the remaining images on Windows, including materials that
   cannot draw together. For example, two masks read through the same
   channel can share one image if each shader can read its own channel.
   It skips shaders already rewritten to route a merged draw. All uses
   must accept the replacement, including those in other renderers and
   material swap clips. If a reader cannot be updated, TENOR retains the
   affected images. It can still share other maps on the same material.

The selector compares memory that can actually be released, reconstruction
error and shader work. An image encoded with loss in the first step is
protected against a second round of lossy encoding. It can still enter a
sparse atlas if TENOR can copy its retained blocks without changing them. An image shared by
two draws saves memory even if the slot count stays the same. For instance,
two masks can be packed into different channels while their materials retain
different culling and depth settings.

The search checks compatible sampler states before considering an atlas.
Sparse images also need a matching border color and space for filtering at
every mip level. Each image is compared with a bounded shortlist. For sets
of up to 18 images with overlapping proposals, TENOR chooses the combination
with the greatest total benefit among the proposals it evaluated. Larger
sets use a greedy selection to limit build time.

| Representation | Useful for |
| --- | --- |
| Native texture bindings | Different dimensions, sampler settings, animated inputs or detailed images |
| Single-channel blocks | A single mask read through one color channel |
| Channel packing | Masks, repeated channels and uniform values |
| Sparse texture atlas | Small regions with the same background across mip levels |
| Shared color basis | Related images that can be reconstructed by a small linear transform or a fitted nonlinear residual |

For two to four related color textures, TENOR tries to keep one original
and reconstruct the others from its colors. The fit can use the smaller
mips as well as the top level. With **Minimize Material Slots**, a merged
draw can also use a small nonlinear correction on individual variants.

Consider two versions of a garment with the same fabric and different
trim. A color that appears in both the fabric and trim may need two
different replacements. When lossy packing is allowed, TENOR can
build one shared texture from channels of both versions. Each material
recovers its colors with a single hardware sample and an affine transform.
The encoder runs in the editor and keeps the original UVs and mip count.
It requires a linear color project, a Direct3D 11 editor and two matching
sRGB BC1 or BC3 textures with identical alpha.

TENOR checks the reconstructed images against every original mip and
tests filtered samples for the shared encoding. An accent that fits at
full resolution can fail on a smaller mip. In that case TENOR discards
the candidate. The same quality preset and memory budget apply to all
candidates, and the shader pays for decoding only when a candidate wins.

Packed samples use hardware filtering. Sparse maps retain the original
coordinates for gradient calculation before wrapping and atlas mapping.
Point sampling, incompatible sampler state, unsupported operations and
unresolved texture reads restrict the available candidates. TENOR uses
ordinary 2D textures and keeps mip streaming enabled for generated images
with multiple levels. A material merge can remain useful even when separate
texture bindings win.

## VRChat Safety Fallback

The **VRChat Safety Fallback** settings control how materials look when VRChat
[replaces its shader](https://creators.vrchat.com/avatars/shader-fallback-system/).
The generated custom shader continues to read the original surface coordinates.

| Mode | Result |
| --- | --- |
| **Preserve Original** | ALTO keeps incompatible fallback surfaces separate. |
| **Atlas** | Bake a shared base-color image. The default size is 256 × 256. |
| **Color Only** | Use representative colors. Compatible surfaces can use vertex colors. Other surfaces use a small palette or an image with alpha coverage. |

### Separate draws

With **Allow Shader Changes Across Draws** and **Optimize Individual Textures**
enabled, **Atlas** also lets separate materials share a decoded main texture.
Each original image keeps its own smaller fallback in `_MainTex`. TENOR copies
existing mip levels up to **Fallback Texture Size** and leaves the mesh,
UVs, tiling, tint and offset intact. The default limit is 256 pixels on the
longer side. This works with **Pack Textures in Merged Draws** off.

A fallback image is charged once per original texture, even when several
materials or swap clips use it. The shared image plus the fallback images
must consume fewer bytes than the originals. Images that already fit the
limit, unverified readers and excluded textures keep their bindings.
**Preserve Original** and **Color Only** keep primary fallback textures
intact on separate draws.

### Appearance of merged draws

Atlas and Color Only simplify the fallback appearance. Fine detail, tint,
alpha edges, highlights, normal maps and emission can change. TENOR leaves
a group separate if the original shader cannot recover its coordinates
or ALTO cannot verify the generated draw.

**Allow Secondary Fallback Changes** is on by default for Atlas and Color
Only. It allows differences in secondary fallback properties such as
smoothness, including values saved by a previous shader. The selected
base-color and alpha treatment still applies. The regular shader must
still receive its own inputs for each material. Turn this option off for
stricter checks on secondary properties, or use **Preserve Original** to
keep the entire fallback contract.

## Limits and troubleshooting

- Start with **Optimize Individual Textures** alone to measure memory savings. For a
  slot-count target, try **Minimize Material Slots** on the ALTO component.
  A single draw can cost more GPU time if it needs more samples or vertex data.
- Different keywords, shader passes, render queues, stencil, culling, blend
  or depth states can prevent a merge. Independent material swaps and
  animation signals also matter. Slot ordering follows the ALTO mesh policy.
- The first generated-shader check can take tens of minutes on large shaders
  with many lighting, shadow and stereo variants. ALTO caches successful
  checks. Leave **Allow Shader Changes Across Draws** off to limit the
  independent search to options that work with the original shaders.
- Texture evaluation requires a compute-capable editor. Test the final
  material in the destination build. Editor image metrics do not predict
  every viewing distance, lighting condition or headset.

## License

[MIT OR Apache-2.0](LICENSE.md).
