# Dashboard Redesign Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Give the cFactory dashboard a dark, full-window layout with a left sidebar that groups runs under Queue, Active runs and Finished.

**Architecture:** `MainLayout` becomes a full-viewport grid (top bar, sidebar, main area). Two new components, `TopBar` and `RunSidebar`, read `FactoryStateStore` directly and appear on every page. `Home` becomes an overview, `RunDetail` keeps its logic and loses its crumb, and `app.css` is rewritten with one dark token set.

**Tech Stack:** Blazor Server on .NET 10, hand-written CSS, bUnit + xUnit (`tests/CFactory.Dashboard.Tests`).

**Spec:** `docs/superpowers/specs/2026-11-24-dashboard-redesign-design.md`

## Global Constraints

- Work on a new branch `dashboard-redesign` created from `main`.
- Dark theme only: `color-scheme: dark`, no `prefers-color-scheme` block, no light tokens.
- Layout fills `100vw` × `100vh`; no `max-width` on the page or main area; sidebar flush against the left window edge.
- Sidebar group order is exactly: Queue, Active runs, Finished.
- No new NuGet packages. No CDN fonts, scripts or stylesheets; everything from `wwwroot`.
- No changes to `CFactory.Contracts`, `FactoryHub`, `FactoryStateStore`, `CFactory.Host` or any other project outside `src/CFactory.Dashboard` and `tests/CFactory.Dashboard.Tests`.
- Monitor-only: no buttons that act on runs.
- Live behaviour that exists today must survive: ticking durations, output following, reconnect back-fill, the connected / not connected badge text (`Factory connected`, `Factory not connected`).
- Every component that subscribes to `Store.Changed` follows the pattern in the current `Home.razor`: `InvokeAsync`, a `_disposed` guard, unsubscribe in `Dispose`.

## Review Focus

- **Very long run title** in the sidebar: one line, cut with an ellipsis, full title available as the `title` attribute; the sidebar never grows wider or scrolls sideways. (Task 1 test, Task 3 CSS.)
- **Hundreds of finished runs:** the sidebar scrolls on its own; the top bar and main area stay put. (Task 3, checked by eye.)
- **Selected run changes group** (Queued → Running → Succeeded while open): it stays highlighted in its new group. (Task 1 test.)
- **Factory disconnected:** the sidebar keeps the last known runs and the badge flips; nothing is blanked. (Task 1 test.)
- **Unknown run id** (`/runs/999`): no sidebar item highlighted, main area shows `Run not found.`, layout intact. (Task 2 test.)

---

### Task 1: TopBar, RunSidebar and the layout shell

**Files:**
- Create: `src/CFactory.Dashboard/Components/TopBar.razor`
- Create: `src/CFactory.Dashboard/Components/RunSidebar.razor`
- Modify: `src/CFactory.Dashboard/Components/Layout/MainLayout.razor`
- Test: `tests/CFactory.Dashboard.Tests/TopBarTests.cs`, `tests/CFactory.Dashboard.Tests/RunSidebarTests.cs`

**Interfaces:**
- Consumes: `FactoryStateStore` (`Queue`, `Active`, `Finished`, `MachineName`, `FactoryConnected`, `Changed`), `RunFormat.Duration`, `RunFormat.StateClass`, `ConnectionBadge`.
- Produces (markup that Task 3 styles; names are fixed):
  - `TopBar`: `<header class="topbar">` containing `<a class="brand" href="/">cFactory</a>`, `<span class="machine">` (only when a machine name is known) and `<ConnectionBadge>`.
  - `RunSidebar`: `<nav class="sidebar" aria-label="Runs">` with three `<section class="group" data-group="queue|active|finished">`. Each group: `<button class="group-header" aria-expanded="true|false">` holding `<span class="chevron">`, `<span class="group-name">` and `<span class="count">`; then, only while expanded, `<ul class="group-items">` of `<li>` each holding a `NavLink` with class `run-item`, `href="/runs/{id}"`, `title="{run.Title}"`, `Match="NavLinkMatch.All"`, containing `<span class="dot state-{state}">`, `<span class="run-id">#{id}</span>`, `<span class="run-title">`, `<span class="run-time">`. An empty expanded group renders `<p class="group-empty">` instead of the list.
  - `MainLayout`: `<div class="shell">` containing `<TopBar />`, `<RunSidebar />`, `<main class="main">@Body</main>`; the existing `#blazor-error-ui` block stays.
- Fixed copy: group names `Queue`, `Active runs`, `Finished`; empty notes `Queue is empty`, `No active runs`, `Nothing finished yet`.
- Behaviour: all groups start expanded; collapsed state lives in the component only (not kept across reloads). `run-time` is `RunFormat.Duration(run, now)`; a one-second ticker re-renders only while `Store.Active.Count > 0`.

- [ ] **Step 1: Create the branch**

Run: `git checkout -b dashboard-redesign`

- [ ] **Step 2: Write the failing TopBar tests**

Same fixture style as `HomePageTests` (a `FactoryStateStore` registered as singleton). Tests:

```csharp
[Fact] public void TopBar_shows_not_connected_when_disconnected()
// Markup contains "Factory not connected", not "Factory connected"; no ".machine" element.

[Fact] public void TopBar_shows_connected_and_machine_name()
// after SetConnected("c1", new FactoryStateDto("DEVBOX", [])): "Factory connected"; Find(".machine").TextContent contains "DEVBOX"

[Fact] public void TopBar_flips_when_factory_disconnects()
// SetConnected then SetDisconnected("c1"); WaitForAssertion "Factory not connected"

[Fact] public void TopBar_brand_links_home()
// Find("a.brand").GetAttribute("href") == "/"

[Fact] public void TopBar_survives_store_changes_after_it_is_disposed()
```

- [ ] **Step 3: Write the failing RunSidebar tests**

Use the `Run(...)` helper from `HomePageTests` (copy it). Tests:

```csharp
[Fact] public void Sidebar_groups_are_in_order_queue_active_finished()
// FindAll(".group").Select(g => g.GetAttribute("data-group")) == ["queue", "active", "finished"]
// FindAll(".group-name").Select(TextContent) == ["Queue", "Active runs", "Finished"]

[Fact] public void Sidebar_lists_runs_in_their_group_with_counts()
// runs: (2, Running), (3, Queued), (4, Queued), (1, Succeeded)
// group queue: count text "2", items contain "title 3" and "title 4", not "title 2"
// group active: count "1", contains "title 2"; group finished: count "1", contains "title 1"

[Fact] public void Sidebar_items_link_to_the_run_and_carry_the_full_title()
// Run(5, Queued): Find(".run-item") href == "/runs/5", title attribute == "title 5", ".run-id" text "#5"

[Fact] public void Sidebar_item_shows_a_state_dot()
// Run(1, "Failed", started: T0, finished: T0): Find(".run-item .dot").ClassList contains "state-failed"

[Fact] public void Sidebar_shows_empty_note_per_group()
// no runs: markup contains "Queue is empty", "No active runs", "Nothing finished yet"; counts are all "0"

[Fact] public void Sidebar_group_collapses_and_expands()
// one queued run; click the queue group's .group-header:
//   aria-expanded == "false", no ".run-item" inside that group, count still "1"
// click again: aria-expanded == "true", item is back

[Fact] public void Sidebar_highlights_the_current_run()
// Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/3") before Render;
// runs 3 and 4 queued: the item for 3 has class "active", the item for 4 does not

[Fact] public void Sidebar_highlight_follows_a_run_into_its_new_group()
// at /runs/3, run 3 queued; Apply(Run(3, "Running", started: T0));
// WaitForAssertion: group active contains a ".run-item.active" with href "/runs/3"; group queue has no items

[Fact] public void Sidebar_keeps_runs_when_the_factory_disconnects()
// SetConnected with one queued run, then SetDisconnected("c1"): item still present

[Fact] public void Sidebar_shows_duration_for_a_finished_run()
// Run(1, "Succeeded", started: T0, finished: T0.AddSeconds(8)): ".run-time" text "0:08"

[Fact] public void Sidebar_survives_store_changes_after_it_is_disposed()
```

- [ ] **Step 4: Run the new tests and see them fail**

Run: `dotnet test tests/CFactory.Dashboard.Tests --filter "FullyQualifiedName~TopBarTests|FullyQualifiedName~RunSidebarTests"`
Expected: build error, `TopBar` and `RunSidebar` do not exist.

- [ ] **Step 5: Implement `TopBar.razor` and `RunSidebar.razor`** as described under Interfaces.

- [ ] **Step 6: Replace `MainLayout.razor` body** with the `.shell` structure under Interfaces.

- [ ] **Step 7: Run the tests**

Run: `dotnet test tests/CFactory.Dashboard.Tests`
Expected: new tests pass. `HomePageTests` still pass (Home is unchanged in this task).

- [ ] **Step 8: Commit**

```bash
git add src/CFactory.Dashboard/Components tests/CFactory.Dashboard.Tests
git commit -m "feat(dashboard): top bar, run sidebar and layout shell"
```

---

### Task 2: Overview page and run view structure

**Files:**
- Modify: `src/CFactory.Dashboard/Components/Pages/Home.razor`
- Modify: `src/CFactory.Dashboard/Components/Pages/RunDetail.razor` (markup only; the `@code` block is not changed)
- Test: `tests/CFactory.Dashboard.Tests/HomePageTests.cs`, `tests/CFactory.Dashboard.Tests/RunDetailPageTests.cs`

**Interfaces:**
- Consumes: `RunTable` (unchanged), `FactoryStateStore`.
- Produces (markup that Task 3 styles):
  - `Home`: `<div class="overview">` with `<h1>Overview</h1>`; `<div class="tiles">` with three `<div class="tile" data-tile="queued|active|finished">`, each `<span class="tile-value">` (the count) and `<span class="tile-label">` (`Queued`, `Active`, `Finished`); then `<section data-section="recent">` with `<h2>Recently finished</h2>` and a `RunTable` (`ShowTokens="true"`) of the first 20 of `Store.Finished`, or `<p class="empty">Nothing finished yet</p>`.
  - `Home` no longer renders the top bar or connection badge, and no longer needs the one-second ticker (finished runs do not tick).
  - `RunDetail`: the `<p class="crumb">` is removed. Everything else is wrapped in `<div class="run-view">`; the agent output `<section>` gets `class="output-section"`. All other class names stay as they are.

- [ ] **Step 1: Rewrite `HomePageTests` for the overview**

Delete the banner, machine-name, heading-order and per-section tests (their behaviour moved to Task 1's components). Keep the fixture and `Run` helper. Tests:

```csharp
[Fact] public void Home_tiles_show_counts()
// runs: (2, Running), (3, Queued), (4, Queued), (1, Succeeded)
// Find("[data-tile=queued] .tile-value").TextContent == "2"; active "1"; finished "1"

[Fact] public void Home_lists_recent_finished_runs()
// Run(1, "Succeeded", "text", "haiku", T0, T0.AddSeconds(8), 1000, 204) plus one Queued run
// rows of section[data-section="recent"]: contain "title 1", "Succeeded", "0:08", "1 204 tokens"; not the queued title

[Fact] public void Home_shows_at_most_20_recent_runs()
// 25 succeeded runs: 20 rows

[Fact] public void Home_rows_link_to_the_detail_page()
[Fact] public void Home_shows_empty_text_when_nothing_finished()   // "Nothing finished yet"
[Fact] public void Home_updates_when_store_changes()               // queued tile "1" → Apply Running → queued "0", active "1"
[Fact] public void Home_state_is_shown_as_text_with_a_state_class() // unchanged from today
[Fact] public void Home_survives_store_changes_after_it_is_disposed()
```

- [ ] **Step 2: Add RunDetail tests**

```csharp
[Fact] public void Detail_has_no_back_link()
// no element matching ".crumb"; markup does not contain "All runs"

[Fact] public void Detail_for_an_unknown_run_says_not_found()
// RenderDetail(999) with an empty connected store: markup contains "Run not found."
```

Search `RunDetailPageTests.cs` for `crumb` and `All runs`; remove any assertion that expects them.

- [ ] **Step 3: Run and see the new tests fail**

Run: `dotnet test tests/CFactory.Dashboard.Tests --filter "FullyQualifiedName~HomePageTests|FullyQualifiedName~RunDetailPageTests"`
Expected: FAIL on the tile, recent-section and no-back-link tests.

- [ ] **Step 4: Rewrite `Home.razor`** to the overview under Interfaces.

- [ ] **Step 5: Edit `RunDetail.razor` markup** as under Interfaces.

- [ ] **Step 6: Run all dashboard tests**

Run: `dotnet test tests/CFactory.Dashboard.Tests`
Expected: all pass.

- [ ] **Step 7: Commit**

```bash
git add src/CFactory.Dashboard/Components/Pages tests/CFactory.Dashboard.Tests
git commit -m "feat(dashboard): overview page; run view without back link"
```

---

### Task 3: Dark full-window styling

**Files:**
- Modify: `src/CFactory.Dashboard/wwwroot/app.css` (rewrite)
- Modify: `src/CFactory.Dashboard/Components/App.razor:7` (`<meta name="color-scheme" content="dark" />`)
- Modify: `src/CFactory.Dashboard/Components/Layout/ReconnectModal.razor.css` only if it clashes with the dark palette

**Interfaces:**
- Consumes: every class name listed in Tasks 1 and 2, plus the existing ones (`.state`, `.state-*`, `.conn`, `.conn-up`, `.conn-down`, `table.runs`, `.table-scroll`, `.run-header`, `.failure`, `.note`, `dl.meta`, `details.snapshot`, `.output-log` and its `.line*` children, `.output-hidden`, `.empty`, `#blazor-error-ui`, `.blazor-error-boundary`).

Requirements the CSS must meet:

- `:root { color-scheme: dark; }` with one token set; no `@media (prefers-color-scheme)`.
- `html, body { height: 100%; margin: 0; overflow: hidden; }`.
- `.shell`: grid, `height: 100vh`, `width: 100vw`, `grid-template-columns: 300px minmax(0, 1fr)`, `grid-template-rows: auto minmax(0, 1fr)`; `.topbar` spans both columns. No `max-width` and no horizontal margin anywhere in the shell.
- `.sidebar`: own vertical scroll (`overflow-y: auto`), no horizontal scroll, a surface one step off the page background, a right border.
- `.main`: own scroll, padding about `1.25rem 1.5rem`, no `max-width`.
- `.run-item`: one line; `.run-title` takes the remaining width with `overflow: hidden; text-overflow: ellipsis; white-space: nowrap; min-width: 0`; `.run-time` right-aligned with `font-variant-numeric: tabular-nums`; a hover surface; `.run-item.active` clearly marked (accent left bar plus a lighter surface).
- `.dot`: a 8px circle coloured by `state-*` (queued grey, running blue, succeeded green, failed red, stopped amber); the running dot pulses, and the pulse is switched off under `@media (prefers-reduced-motion: reduce)`.
- `.group-header`: full-width button, no default button chrome, uppercase small label, `.count` as a pill on the right; `.chevron` rotates on `[aria-expanded="false"]`; visible `:focus-visible` outline.
- `.tiles`: grid `repeat(auto-fit, minmax(180px, 1fr))`; `.tile-value` large with tabular numbers.
- `.run-view`: flex column filling the main area's height; `.output-section` has `flex: 1; min-height: 16rem` and `.output-log` fills it (replaces the fixed `height: 28rem; max-height: 70vh`).
- State colours must keep at least 4.5:1 contrast for text on their backgrounds.
- `@media (max-width: 800px)`: `.shell` becomes one column, `body` scrolls, `.sidebar` sits above `.main` with `max-height: 40vh`.
- System font stack and mono stack stay as they are.

Suggested starting palette (builder may tune): background `#0d1117`, sidebar/surface `#151b23`, raised surface `#1c232d`, border `#2a3340`, text `#e6edf3`, muted `#8b97a7`, accent `#58a6ff`, ok `#3fb950`, bad `#f85149`, stop `#d29922`.

- [ ] **Step 1: Rewrite `app.css`** to meet the requirements above.

- [ ] **Step 2: Set the colour-scheme meta** in `App.razor` to `dark`.

- [ ] **Step 3: Build and test**

Run: `dotnet build CFactory.slnx` then `dotnet test`
Expected: 0 errors; all tests pass.

- [ ] **Step 4: Look at it in a browser**

Run the dashboard on a free loopback port with `dotnet run --project src/CFactory.Dashboard` (see `Program.cs` and `Properties/launchSettings.json` for the URL), without a factory. Check at 1920px and at 700px wide: sidebar flush left, no empty band on either side, three groups in order with empty notes, `Factory not connected` badge, `/runs/999` shows `Run not found.` inside the layout. Take screenshots if a browser tool is available. Do **not** start `cfactory` on the default ports or the default state directory; a view with real runs is checked by the user after `install.ps1`.
Expected: matches the requirements; report anything that could not be observed.

- [ ] **Step 5: Commit**

```bash
git add src/CFactory.Dashboard
git commit -m "feat(dashboard): dark full-window theme"
```
