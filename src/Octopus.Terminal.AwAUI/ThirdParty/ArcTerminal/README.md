# Temporary Arc terminal backend for Octopus #512

Based on [AwA.Arc v0.3.11](https://github.com/AwAUI/AwA.Arc/tree/v0.3.11/src/AwA.Arc.Terminal/Core) (7ea57ed2a768c471603a44ec62519c1b2a040cc7). See LICENSE.

The released backend discards cells when columns shrink. The screen buffers are private
and the backend is sealed, so the fix has to run inside the backend. These files contain
the managed backend and the internal KittyGraphicsState from TerminalGraphicsDecoder.cs,
moved into a private namespace and formatted for Octopus. ReflowPrimary maps the primary
buffer, cursor, selection, viewport and graphics anchors when the width changes. Alternate
screen applications still redraw their own fixed grid.

The renderer, snapshot types, image decoder and protocol remain in the standard Arc
packages. No local NuGet feed or sibling checkout is needed. When updating Arc, compare
these two files with the corresponding upstream sources. Once Arc ships reflow, remove
this directory and the alias in TerminalCore.cs, switch the small-history test to the
package backend and rerun Octopus.Terminal.AwAUI.Tests.
