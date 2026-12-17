# Changelog

## 0.0.1

- First release of TENOR. Install it from **Noname > Install TENOR** on the avatar root or from the ALTO Installer. Requires ALTO 0.0.40 or later in the 0.0 series and TexTransTool 1.0.2 or later in the 1.x series.
- Choose **High**, **Balanced** or **Compact**. Customize resolution, compression and error limits, or exclude textures that must remain unchanged.
- Evaluate color, normal maps and masks separately. Check small markings, cutout edges and detail across mip levels. Use the supplied lilToon and Poiyomi rules, create your own shader rules or enable strict sampling checks.
- Plan atlas pages from the UV islands that remain after mesh reduction. Set **Maximum Atlas Pages** independently of quality. The standalone mobile profile defaults to one page and converts materials to a shared reference shader, which can change their appearance.
- Share texture channels and pack compatible inputs for ALTO's merged draws on Windows. Configure VRChat Safety Fallback appearance and preserve tiled sampling on supported pages.
- Reuse encoded pages across builds and keep compatible source blocks when placement allows.
