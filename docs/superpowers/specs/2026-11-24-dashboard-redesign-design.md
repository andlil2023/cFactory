# Dashboard redesign: dark, full-width, sidebar with run groups

Date: 2026-11-24
Status: approved by the user in conversation (short design)

## Intent and why

The slice-1 dashboard works but the user does not like how it looks: three
stacked tables in a centred 1100px column, following the OS theme. They want a
modern, good-looking dark dashboard that uses the whole browser window, with a
left panel that groups runs.

## Goals

- Dark theme only. The light theme is removed.
- Full browser width and height. No centred column, no empty margin on either
  side of the layout; the sidebar sits flush against the left edge of the
  window.
- A left sidebar, visible on every page, with three expandable groups in this
  order: **Queue**, **Active runs**, **Finished**. Each group header shows its
  count and can be collapsed and expanded.
- The runs themselves are the items in the groups (id, title, state dot, time).
  Clicking one opens that run in the main area on the right; the sidebar stays.
  The selected run is highlighted.
- `/` with no run selected shows an overview in the main area: count tiles
  (queued, active, finished) and a table of recent finished runs.
- The run view keeps everything it shows today: state, failure reason, source,
  snapshot hash, model, tokens, time, PBI snapshot, live agent output.

## Non-goals

- No dashboard actions; it stays monitor-only.
- No changes to the factory, the hub, `CFactory.Contracts`, or
  `FactoryStateStore` behaviour.
- No new data shown that the dashboard does not already receive.

## Anti-goals

- A layout that leaves large unused areas on a wide monitor.
- A new UI dependency that grows the container image for three lists.
- Losing the live behaviour that exists today (ticking durations, output
  following, reconnect back-fill, "factory not connected" state).

## Constraints

- Blazor Server, .NET 10, existing `CFactory.Dashboard` project.
- The image is built from a host publish; no network inside the podman VM, so
  no CDN fonts, scripts or stylesheets. Everything is served from `wwwroot`.

## Approaches

**A. Sidebar master-detail with hand-written CSS — chosen.** `MainLayout`
becomes a full-viewport grid: top bar, sidebar, main area. The sidebar is a new
component reading `FactoryStateStore`. `app.css` is rewritten with dark tokens.
No new packages. Fits the existing small CSS and the offline image build.

**B. Component library (MudBlazor or Fluent UI Blazor).** Ready-made drawer and
tree components and a polished default look, but a new dependency, a larger
image, and its own styling system to fight for a three-list viewer. Rejected.

**C. Restyle the existing stacked tables only.** Least work, but does not give
the left panel the user asked for. Rejected.

The user approved A.

## Design

- **Layout** (`MainLayout.razor`): CSS grid filling `100vw` × `100vh`.
  Top bar across the full width (product name, machine name, connection
  badge). Below it, a fixed-width sidebar (about 300px) on the left and the
  main area taking all remaining width. Sidebar and main area scroll
  independently; the page itself does not scroll. The main area has padding but
  no `max-width`.
- **Sidebar** (new component): three groups in the order Queue, Active runs,
  Finished. Header: chevron, name, count. Groups start expanded; collapsed
  state is kept for the life of the page (builder's call whether it survives a
  reload). An empty group shows a muted one-line note. Items link to
  `/runs/{id}`; the item for the current route is highlighted. Running items
  show a ticking duration.
- **Overview** (`Home.razor`): count tiles and a recent-finished table (reuse
  `RunTable`). The top bar and connection badge move into the layout.
- **Run view** (`RunDetail.razor`): same content, restyled; the "All runs"
  crumb goes away because the sidebar replaces it. The output log fills the
  remaining height of the main area instead of a fixed 28rem.
- **Narrow windows:** below about 800px the sidebar stacks above the main area.
- **Theme:** `color-scheme: dark`; one set of tokens. State colours keep their
  meaning (queued grey, running blue, succeeded green, failed red, stopped
  amber) and keep enough contrast against the dark surfaces.

## My calls (open to correction)

- Sidebar width about 300px, not resizable.
- Finished group lists what the store already holds, newest first; no paging.
- System font stack stays (no bundled web font).

## Testing

Update the bUnit tests in `tests/CFactory.Dashboard.Tests` (`HomePageTests`,
`RunDetailPageTests`) for the new structure, and add tests for the sidebar:
group order, counts, collapse/expand, empty notes, links, selected item.
Appearance is checked by eye in a browser against the running container.

## Left to the builder

Exact colours, spacing, tile design, component and CSS class names, and
whether the collapsed state persists across reloads.
