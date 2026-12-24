---
name: octopus-fleet-assets
description: Build looks for the Octopus fleet workbench: device models and rooms, drawn in isometric 2.5D from a JSON file. Use when the user wants a new or changed device look or room for the workbench.
---

# Making fleet workbench looks

A look is one folder with one file, `asset.json`. It is pure data: numbers, colors and SVG path strings. Octopus draws it, so there is no code to write. A device may also use a PNG picture from the same folder; do that only when the user has a picture or asks for one, because shapes stay sharp, follow the theme and can be recolored.

There are two kinds:

- **device**: what one machine looks like. It stands on one floor cell.
- **room**: the 8 x 6 cell floor, the walls and the furniture the machines stand in.

## Steps

1. Read `references/format.md`. Read `references/style.md` before you choose shapes and colors.
2. Work out what the user wants from their message. Ask only if you can't tell whether they want a device or a room. Otherwise make a sensible choice and say what you chose.
3. Copy `templates/device/asset.json` or `templates/room/asset.json` into a new folder in the directory given in the message, usually `~/.octopus/fleet-assets/<id>/asset.json`. The folder name must be the same as `id`. If that folder already exists and the user did not ask to change it, pick another id.
4. Write the shapes from back to front. Start with the large forms, check them, then add detail.
5. Check it. Call the `check_fleet_asset` tool with the absolute path of the file. It lists every mistake, or returns `preview_path`, a PNG that shows the look in both themes (and a device also offline). If you don't have that tool, run `octopus assets check <file> --preview <file.png>`.
6. Open the picture, really look at it and compare it with the request. Fix what is wrong, then check again. Expect two or three rounds.
7. Tell the user the name of the look and that it is under "My looks" in the workbench. Do not describe the JSON.

## When the user asks for a change

Edit the existing file and keep its `id`, because machines that use the look refer to it. Keep the color keys too: people may have changed those colors for one machine.

## Rules

- Only write inside the look's own folder.
- Give the 2 to 5 colors people will want to change a slot in `colors`. Write everything else as a literal color.
- Fill in `locales` for the language the user writes in, for the name and for every color.
- Rooms choose where the production and lab zones are. Octopus draws the warning markings and enforces the rules, so do not draw your own markings and do not put props on those cells.
