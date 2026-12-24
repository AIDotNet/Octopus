# Style

The aim is a small physical model on a table: clear silhouette, few parts, flat colors.

- **Silhouette first.** The gallery shows a device at 44 px. If it is not recognizable from its outline at that size, change the outline before adding detail.
- **Light comes from the upper left.** Tops are lightest, `left` faces normal, `right` faces darkest. `box` and `cylinder` do this for you. For `poly` and `face`, set `shade` to match: about 14 for tops, -24 for right sides.
- **Three levels of detail.** One or two large forms, a few medium parts (panel, stand, door), then small accents (lights, vents, seams). Stop there.
- **Fill the cell.** A device on the floor should use 50 to 90% of the cell and be 60 to 135 px high. A device on a desk should use most of the desk.
- **Show that it is alive.** Give every device at least one small light with `glow`, or a `screen`. Use `blink` for at most a few lights.
- **Ground it.** End parts at `z` 0. A low, dark base or a slightly wider foot looks better than a box that seems to hover.
- **Colors.** Muted, natural colors for large areas; one saturated accent. Avoid pure black and pure white. Check that a light part does not disappear on a light background: give it a darker edge or base.
- **Both themes.** Use a pair for large neutral areas, with the dark value clearly darker. Colored objects can usually keep one color.
- **Rooms stay calm.** Machines and nameplates sit on top. Keep the floor quiet, the walls lower in contrast than the machines, and put interest on the back walls and in the corners.
