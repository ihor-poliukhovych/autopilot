# Brand

`logo.svg` is the Autopilot logo: a loop with an arrowhead around a steady centre dot. Use it as the icon in docs and the README, at 16 px or larger, on any background.

It is our own design, with one accent colour (`#3b82f6`, a mid-tone blue that contrasts with both white and near-black); the centre dot uses `currentColor`, set by a `prefers-color-scheme` style to dark grey or near-white. It has no scripts, no external references and no embedded images.

## Manual checks when you change it

- Valid XML: the file opens in a browser without an error, and the root is `<svg>`.
- It has a `viewBox` on the root element.
- Readable on light and dark: view it on a white page and on a near-black page.
- Self-contained: no `<script>`, no `href`/`xlink:href`, no `url()`, no raster image.
- Small: under about 4 KB.
