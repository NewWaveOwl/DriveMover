# Desktop design system

The application uses the [Command Center and Guided Migration light concepts](https://www.figma.com/design/G42vxoBfoe7dYPscjGQJe2/DriveMover?node-id=1-2) and the [review revisions](https://www.figma.com/design/G42vxoBfoe7dYPscjGQJe2/DriveMover?node-id=48-1319). Both **Easy** (guided four-step wizard and single-card transfer monitor) and **Pro** (Command Center, Connections, dual-pane File Explorer, Active Transfers, History, and Settings) share the same local worker, SQLite job history, and Oxygen Mono design tokens in `src/DriveMover.Desktop/App.axaml`.

## Color palette and WCAG 2.1 AA contrast

All text and interactive border tokens are verified against WCAG 2.1 AA minimums (**4.5:1** for normal text, **3.0:1** for large text, non-text UI boundaries, and keyboard focus indicators).

| Role | Token | Hex | Verified Foreground / Surface Pair | Contrast Ratio | WCAG AA |
| --- | --- | --- | --- | --- | --- |
| Canvas | `CanvasBrush` | `#F6F6EF` | `InkBrush` (`#14151B`) on Canvas | 16.3 : 1 | Pass (AAA) |
| Panels | `PanelBrush` | `#FFFFFF` | `InkBrush` (`#14151B`) on Panel | 18.1 : 1 | Pass (AAA) |
| Sidebar | `SidebarBrush` | `#E2E8BD` | `InkBrush` (`#14151B`) on Sidebar | 14.5 : 1 | Pass (AAA) |
| Subtle surface | `SubtleBrush` | `#F0F0E9` | `InkBrush` (`#14151B`) on Subtle | 15.6 : 1 | Pass (AAA) |
| Muted text | `MutedBrush` | `#575A52` | Muted on Panel / Canvas / Subtle / Sidebar | 5.5 : 1 – 7.0 : 1 | Pass (AA) |
| Interactive border | `ControlBorderBrush` | `#75796D` | Border on Panel / Canvas / Subtle / Sidebar | 3.5 : 1 – 4.5 : 1 | Pass (AA 1.4.11) |
| Primary | `PurpleBrush` | `#8304FD` | `#FFFFFF` on Primary; Primary link on Panel/Subtle | 6.2 : 1 / 5.5 : 1 | Pass (AA) |
| Focus outline | `FocusBrush` / `PurpleBrush` | `#0B0C10` / `#8304FD` | 2 px `:focus-visible` ring on all surfaces | 4.9 : 1 – 19.3 : 1 | Pass (AA) |
| Lime action | `LimeBrush` | `#C3F531` | `InkBrush` (`#14151B`) on Lime | 14.4 : 1 | Pass (AAA) |
| Blue accent / metric | `BlueBrush` / `BlueTextBrush` | `#1B8FEF` / `#125C9B` | `InkBrush` on Blue badge; `BlueTextBrush` on Panel | 5.4 : 1 / 6.7 : 1 | Pass (AA) |
| Orange accent / error | `OrangeBrush` / `WarningTextBrush` | `#F54007` / `#B42318` | `InkBrush` on Orange badge; Warning on `#FFE3D9` / Panel | 4.9 : 1 / 5.0 : 1+ | Pass (AA) |
| Positive status | `GreenTextBrush` | `#38551C` | `GreenTextBrush` on `SidebarBrush` / `PanelBrush` | 6.3 : 1 / 8.4 : 1 | Pass (AA) |
| Disabled control | `DisabledTextBrush` / `DisabledSurfaceBrush` | `#4F524A` / `#E6E7DF` | Disabled text on Disabled surface / Sidebar | 6.0 : 1+ | Pass |

Decorative dividers (`StrokeBrush` `#D7D9CD`) never carry state or focus boundaries alone; every migration phase, conflict, or failure is paired with an explicit text label (`status-label`).

## Keyboard navigation, focus, and screen-reader semantics

- **Tab order & focus rings:** Every interactive control (`Button`, `ToggleButton`, `TextBox`, `ComboBox`, `CheckBox`, `RadioButton`, `ListBoxItem`) is a keyboard tab stop with a high-contrast 2 px `:focus-visible` ring (`PurpleBrush` on light surfaces, `FocusBrush` `#0B0C10` on filled purple buttons). Layout `ScrollViewer` containers have `IsTabStop="False"` so keyboard focus moves directly between actionable controls.
- **Keyboard shortcuts (when focus is outside a text input):**
  - `Ctrl+N`: Open the New Migration wizard (Easy) or setup dialog (Pro).
  - `Ctrl+1` … `Ctrl+9`: Navigate directly to the corresponding workspace section in the sidebar.
  - `Ctrl+Shift+E` / `Ctrl+Shift+P`: Switch between Easy and Pro mode immediately.
  - `F5`: Refresh detected drives and direct-cloud connections.
  - `Escape`: Cancel/close open modal dialogs (`IsCancel="True"`).
- **Accessible names and disabled states:** All buttons, inputs, combo boxes, list boxes, and progress bars declare explicit `Content` or `AutomationProperties.Name` (enforced in CI by `AccessibilityAndLayoutTests`). `ToolTip.ShowOnDisabled="True"` is enabled globally so disabled actions (such as **Start verified copy** prior to dry-run review or **Review selected copy** before choosing folders) explain what prerequisite is required.

## Responsive layout and DPI scaling

- **Minimum window bounds:** `MainWindow` uses `MinWidth="860" MinHeight="520"`, `MigrationDialog` uses `MinWidth="680" MinHeight="480"`, `EasyMigrationDialog` uses `MinWidth="520" MinHeight="460"`, and `AgentSettingsDialog` uses `MinWidth="520" MinHeight="440"`. These bounds fit standard laptop screens (`1366×768` at 100%–150% scaling and `1920×1080` at 100%–200% scaling) without clipping bottom dialog footers.
- **Adaptive containers:** Action bars use `WrapPanel`, primary workspaces and dialog cards wrap in vertical `ScrollViewer`s, the transfer activity bar chart scrolls horizontally when narrower than 45 samples, `ExplorerPane` scales its entry viewport fluidly (`MinHeight="160" MaxHeight="340"`) instead of locking to a fixed pixel height, and status/summary strings use `TextWrapping="Wrap"` or `TextTrimming="CharacterEllipsis"` with full `ToolTip.Tip` text.

## Remaining limitations

- Automated CI verifies WCAG contrast tokens, XAML `AutomationProperties` coverage, minimum viewport dimensions, and ViewModel state transitions deterministically. Physical assistive-technology verification with Narrator (Windows), VoiceOver (macOS), and Orca (Linux) remains a manual release check because Avalonia UIA/AT-SPI tree announcements depend on the host desktop session.
