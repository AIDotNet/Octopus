# asset.json

Unknown properties are errors, so a typo is reported instead of ignored.

## Coordinates

Every position is `[x, y, z]`.

- `x` runs to the **lower right**, `y` to the **lower left**. Both are in cells.
- `z` is height in **pixels**. One cell is about 67 px long along each axis, so a cube is `"size": [0.5, 0.5, 33]`.

For a device, the cell goes from `0` to `1` on both axes and its center is `[0.5, 0.5, 0]`. For a room, `x` goes from `0` to `8` and `y` from `0` to `6`.

The viewer looks from the bottom corner of the screen. Three sides of a box are visible:

| Side | Plane | Seen on screen |
|---|---|---|
| `left` | constant `y`, at the larger `y` | lower left, normal brightness. This is the **front**: put screens and buttons here |
| `right` | constant `x`, at the larger `x` | lower right, darker |
| `top` | constant `z` | top, lighter |

**Shapes are drawn in list order.** Nothing is sorted for you. List shapes from back (small `x + y`, low `z`) to front (large `x + y`, high `z`), and put details after the surface they sit on. Lift a detail 0.001 to 0.003 off its surface.

## Common properties

| Property | Value |
|---|---|
| `format` | `1` |
| `kind` | `"device"` or `"room"` |
| `id` | lowercase letters, digits, hyphens; same as the folder name |
| `name` | up to 24 characters |
| `locales` | optional: `{ "zh-CN": { "name": "灯塔", "colors": { "body": "塔身" } } }` |
| `colors` | up to 12 slots: `"body": { "name": "Body", "value": "#c9ced2" }` |

A color is `"#rrggbb"`, or `["#light", "#dark"]` for the light and dark theme. In a device, a slot may be `"auto"`: it takes the room's desk color.

## Shapes

Every shape except `use` and `screen` needs `color`: a slot key, `"#rrggbb"` or a light/dark pair.

| `type` | Properties |
|---|---|
| `box` | `at` = corner with the smallest x, y, z. `size` = `[along x, along y, height]`. The three sides are shaded for you |
| `face` | A flat rectangle. `side` `left`: `size` = `[along x, height]`. `right`: `[along y, height]`. `top`: `[along x, along y]` |
| `cylinder` | `at` = center of the base, `r` = radius in cells, `h` = height, `r2` = radius at the top (optional; `0` gives a cone, `h: 0` gives a flat disc) |
| `disc` | A circle. `at` = center, `r` in **pixels**, `side` = `right` (default), `left` or `top` |
| `poly` | `points` = 3 to 40 `[x, y, z]`, for slanted surfaces and free forms |
| `path` | Flat SVG path `d` in a 24 x 24 box, centered on `at`, enlarged by `scale`. It faces the viewer, so use it for clouds, plants and symbols |
| `screen` | A live screen: `side` `left` or `right`, `size` = `[width, height]`. `tilt` leans the top back, in cells (`-0.09` leans it away). Octopus fills it with code, a chart or the machine's status |
| `use` | Ready-made parts: `prop` `"desk"` (needs a color slot `desk`) or `"plant"` (needs `leaf`). `at` = `[x, y]` of the cell |

Optional on every shape except `use` and `screen`:

| Property | Effect |
|---|---|
| `shade` | -100 (black) to 100 (white). Use it for variations of a slot, so they follow when the color changes |
| `opacity` | 0 to 1 |
| `glow` | Lit while the machine is online, gray when it is not |
| `blink` | Blinks slowly while online. For small lights |
| `float` | Moves up and down slowly while online |
| `beam` | Only drawn while online. For light beams |

## Device

| Property | Value |
|---|---|
| `height` | 20 to 200: the highest point in pixels. The nameplate goes above it |
| `shapes` | up to 400. May be left out when there is an `image` |
| `image` | optional picture, drawn over the shapes: `{ "file": "device.png", "offline": "device-off.png", "width": 120 }` |

A picture is a PNG next to `asset.json`: 8 bits per channel, not interlaced, at most 2048 x 2048 pixels and 6 MB, with a transparent background. 480 pixels wide is plenty. `width` is its width in the scene, 20 to 160; a cell is 120 wide. The middle of the lower edge stands on the front corner of the cell, so crop empty space away. Without `offline` the same picture is shown faded while the machine is not reachable.

Keep everything inside the cell. A desk top is at `z` 37.

## Room

| Property | Value |
|---|---|
| `outside` | color around the room |
| `desk` | color for desks set to `auto` |
| `cable` | color of the cables between machines |
| `floor` | `"plank"` or `"tile"`; its color is the slot `floor`, which is required |
| `zones` | `{ "prod": [left, top, right, bottom], "lab": [...] }` in whole cells; right and bottom are exclusive. At least 2 x 2 each, no overlap |
| `blocked` | cells no machine can stand on, `[[0, 0], [7, 5]]`; up to 16. List every cell with a prop on it |
| `walls` | drawn first, behind the floor. The back walls are the planes `y = 0` (`side: left`) and `x = 0` (`side: right`). 150 px is a good height |
| `ground` | drawn on the floor: rugs, lines, grass |
| `props` | standing objects. They are sorted by cell together with the machines, so list each object's shapes together and keep each object inside one cell |

Leave at least 12 cells outside the zones free, and place the zones where the walls do not hide them.
