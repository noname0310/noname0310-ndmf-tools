# Changelog

## 0.0.2

- Requires ALTO 0.0.41 or later in the 0.0 series.
- Improve texture sharing for color variants with small, differently colored details. Evaluate shared color encodings across mip levels and filtered samples, and apply nonlinear correction only to variants that need it.
- Let separate draws share a decoded main texture when **Allow Shader Changes Across Draws**, **Optimize Individual Textures** and the **Atlas** fallback are enabled. Keep each material's tiling and offset and copy its existing smaller mip levels for the fallback. Skip sharing when the combined images would save no memory.
- Add **Allow Secondary Fallback Changes** for merged materials using Atlas or Color Only. It is on by default. Disable it for stricter checks on secondary properties, or use **Preserve Original** to keep the full fallback contract.
- Respect **Main Texture Minimum** and **Other Texture Minimum** when choosing individual texture resolutions, including rectangular textures.

## 0.0.1

- First release of TENOR. Install it from **Noname > Install TENOR** on the avatar root or from the ALTO Installer. Requires ALTO 0.0.40 or later in the 0.0 series and TexTransTool 1.0.2 or later in the 1.x series.
- Choose **High**, **Balanced** or **Compact**. Customize resolution, compression and error limits, or exclude textures that must remain unchanged.
- Evaluate color, normal maps and masks separately. Check small markings, cutout edges and detail across mip levels. Use the supplied lilToon and Poiyomi rules, create your own shader rules or enable strict sampling checks.
- Plan atlas pages from the UV islands that remain after mesh reduction. Set **Maximum Atlas Pages** independently of quality. The standalone mobile profile defaults to one page and converts materials to a shared reference shader, which can change their appearance.
- Share texture channels and pack compatible inputs for ALTO's merged draws on Windows. Configure VRChat Safety Fallback appearance and preserve tiled sampling on supported pages.
- Reuse encoded pages across builds and keep compatible source blocks when placement allows.
