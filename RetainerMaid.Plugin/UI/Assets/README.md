# Gothic Maid UI Assets

Asset folders for optional static visual customizations:

- `Icons/`: Optional custom UI vector/glyph PNGs (FFXIV game item icons are never duplicated here; they are loaded dynamically via Dalamud `ITextureProvider` + `GameIconLookup`).
- `Decorations/`: Optional static lace divider or ribbon PNGs.
- `Mascot/`: Optional custom mascot sprites (`maid_neutral.png`, `maid_happy.png`, `maid_thinking.png`, `maid_concerned.png`, `maid_surprised.png`). When absent, `MaidAssetProvider` synthesizes lightweight procedural pixel-art sprites or falls back to text emblems so the plugin never fails on missing assets.
- `Fonts/`: Optional licensed TTF font overrides (by default, Dalamud's managed font atlas is used for full CJK/FFXIV glyph compatibility).
