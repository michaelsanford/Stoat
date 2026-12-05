# Logos

The Stoat mark: a prompt chevron, a three-dot ellipsis, and the stoat's tail tip as the cursor. Two inks: the mark ink and the tail-tip accent.

- `stoat-mark-on-dark.svg`: mark #f2f2f2 (`text-emphasis`, Campbell), tip #3b78ff (Campbell Bright Blue). Use on `surface-canvas`, `surface-panel` and any dark ground.
- `stoat-mark-on-light.svg`: mark #0c0c0c, tip #0037da (Campbell Blue). Use on light grounds.
- `stoat-mark-mono-white.svg`, `stoat-mark-mono-black.svg`: one ink for single-colour print, embossing, watermarks and anywhere the accent cannot render.
- `stoat-app-icon.svg` / `stoat-app-icon-1024.png`: Windows and generic app tile (full bleed, #0c0c0c with a #383838 1px rim).
- `stoat-app-icon-macos.svg` / `stoat-app-icon-macos-1024.png`: macOS tile on the 1024 grid (824 tile, 100 margin) for `.icns`.
- `favicon.svg`: docs-site favicon. `stoat-favicon-16-tile.svg`: hand-hinted 16 px version on its tile; use it for every 16 px slot instead of scaling the master.

Clear space is one dot (8 units of the 64 grid) on every side; the master SVGs include it. Minimum size: 20 px for the master, below that the hinted 16. Never recolour the tail to a status colour, outline the mark, add effects, or set it on a mid-tone where either ink drops under 3:1.
