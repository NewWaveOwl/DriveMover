# Desktop design system

The application uses the [Command Center and Guided Migration light concepts](https://www.figma.com/design/G42vxoBfoe7dYPscjGQJe2/DriveMover?node-id=1-2) and the [review revisions](https://www.figma.com/design/G42vxoBfoe7dYPscjGQJe2/DriveMover?node-id=48-1319). The current native workspace implements their shared layout, two-pane file explorer, migration setup and review patterns. The broader Easy and Pro mode flows are tracked separately.

The shared Avalonia resources and styles live in `src/DriveMover.Desktop/App.axaml`. Oxygen Mono is the bundled typeface; its font license is beside the font asset.

| Role | Color |
| --- | --- |
| Canvas | `#F6F6EF` |
| Panels | `#FFFFFF` |
| Sidebar | `#E2E8BD` |
| Subtle surface | `#F0F0E9` |
| Text | `#14151B` |
| Muted text | `#575A52` |
| Decorative divider | `#D7D9CD` |
| Interactive border | `#818578` |
| Primary | `#8304FD` |
| Lime | `#C3F531` |
| Blue | `#1B8FEF` |
| Orange | `#F54007` |

Use shared `Button.primary`, `Button.outline`, `Button.lime`, `Button.nav`, `Button.link`, `Border.card`, and `ProgressBar.migration` styles. Text, combo boxes and checkboxes inherit the font. Captions use 12 px by default, and interactive outlines use a stronger border. Keyboard focus uses the existing Fluent focus support plus a 2 px high-contrast focus border. Status always has a textual label.

The explorer uses one reusable pane component for both endpoints. Its visible metadata and selection estimates are local, and unsupported entries appear as blocked. The migration dialog separates configuration from a reviewable plan and requires explicit replacement approval when needed.
