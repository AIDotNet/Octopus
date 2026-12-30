---
name: octopus-fleet-assets
description: Create or update a device look for the Octopus fleet canvas using isometric 2.5D shapes in a JSON file.
---

# Making fleet workbench looks

A look is one folder with one file, `asset.json`. It is pure data: numbers, colors and SVG path strings. Octopus draws it, so there is no code to write. A device may also use a PNG picture from the same folder; do that only when the user has a picture or asks for one, because shapes stay sharp, follow the theme and can be recolored.

Each device occupies one cell in the drawing.

## Steps

1. Read `references/format.md`. Read `references/style.md` before you choose shapes and colors.
2. Choose the device shape and colors from the user’s request.
3. Copy `templates/device/asset.json` into a new folder in the directory given in the message, usually `~/.octopus/fleet-assets/<id>/asset.json`. The folder name must be the same as `id`. If that folder already exists and the user did not ask to change it, pick another id.
4. Write the shapes from back to front. Start with the large forms, check them, then add detail.
5. Check it. Call the `check_fleet_asset` tool with the absolute path of the file. It lists every mistake, or returns `preview_path`, a PNG that shows the look in both themes and offline. If you don't have that tool, run `octopus assets check <file> --preview <file.png>`.
6. Open the picture, really look at it and compare it with the request. Fix what is wrong, then check again. Expect two or three rounds.
7. Tell the user the name of the look and that it is under "My looks" in the workbench. Do not describe the JSON.

## When the user asks for a change

Edit the existing file and keep its `id`, because machines that use the look refer to it. Keep the color keys too: people may have changed those colors for one machine.

## Rules

- Only write inside the look's own folder.
- Give the 2 to 5 colors people will want to change a slot in `colors`. Write everything else as a literal color.
- Fill in `locales` for the language the user writes in, for the name and for every color.
