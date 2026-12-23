# Lucide icons

The full [Lucide](https://lucide.dev) set (ISC, see `LICENSE`), from `lucide-react` 1.94.0. Plugins name icons as
`lucide:<name>` at run time, so the ones compiled into `ArcIcons` are not enough.

`lucide-icons.txt` is generated; do not edit it by hand:

```bash
node tools/generate-lucide-icons.mjs <path to node_modules/lucide-react> src/Octopus.App/Assets/LucideIcons/lucide-icons.txt
```

One icon per line: the kebab-case name, a tab, then the inner SVG of its 24 x 24 view box. An alias has `=<name>` there
instead. `LucideIconStore` reads it.
