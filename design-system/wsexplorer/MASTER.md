# wsExplorer desktop design system

2026-11-06 · WPF / Windows desktop · preview 8.

## Verified direction

UI/UX Pro Max local searches:

- `file manager --domain product`: **File Manager & Transfer**, Flat Design + Minimalism & Swiss Style, file-tree focused, functional neutrals.
- `selection text contrast --domain ux`: Contrast Readability / Color Contrast, text foreground and surface contrast target 4.5:1.
- `layout grid sizing --stack wpf`: Grid with Auto/* and attached layout properties, StackPanel for linear actions.

The broad design-system query returned a marketing demo/hero pattern. That pattern was discarded after the focused product lookup. Web font imports, mobile touch targets and GSAP snippets do not apply to this desktop tool. Use installed Segoe UI with Malgun Gothic fallback; no download or package is required.

## Structure

- Project panel header with right-aligned add-folder and management icon buttons, each with a text tooltip.
- Project rail: tree and capacity options; keep all tree rows single-line. Analysis and breakdown belong to the selected-folder card, capped at 240 DIP.
- Content workspace: navigation and frequent file commands, secondary actions in a menu, breadcrumb/path, visibly labelled name filter, virtualized file list.
- Status and recent operation results use existing states; empty/filter/no-project states have contextual text and loading has immediate feedback.

## Tokens and interaction

Theme source: `src/PWE.App/Themes/ExplorerTheme.xaml`.

| Role | Value |
|---|---|
| Background / surface / muted surface | #F5F7FB / #FFFFFF / #F8FAFC |
| Main / secondary text | #0F172A / #475569 |
| Accent / hover / pressed | #2563EB / #1D4ED8 / #1E40AF |
| Border | #CBD5E1 |
| Status: ready / blocked / unreachable / unknown | #15803D (`Pwe.Success`) / #B45309 (`Pwe.Warning`) / #B91C1C (`Pwe.Danger`) / #94A3B8 (`Pwe.Disabled`); always paired with a status text |
| Body / secondary text | 13 / 12 DIP |
| Command / navigation target | 32 DIP minimum |
| Tree row / file row | 24 / 32 DIP minimum |
| Spacing | 4 / 8 / 12 / 16 DIP |

Use shared resources, native commands and semantics, visible keyboard focus, stable hover/press bounds and no decorative animation. Accent-button white text has approximately 5.17 / 6.70 / 8.72 contrast in normal / hover / press states. Disabled controls retain native disabled semantics.

Tree selection text and icon tint follow container foreground. Capacity color remains in the bar while selected. Neutral backgrounds keep the detail-card numbers readable. Frozen vector drawings replace emoji icons and are reused across rows. Do not add inline analysis controls or change the established metadata worker bounds.

## Delivery checks

- Verify 900×600 and 1200×800 desktop layouts, command reachability, filter labels and selection contrast.
- Preserve virtualization, recycling, selection/navigation behavior, literal underscores, pause/cancel and completion-only capacity results.
- Ctrl+F focuses the current-folder name filter; Escape clears it. Text editing retains standard copy/paste keys.
- Validate actual WPF screenshots and performance in the release executable. Do not claim mobile, dark-mode or full assistive-technology certification from these desktop checks.
