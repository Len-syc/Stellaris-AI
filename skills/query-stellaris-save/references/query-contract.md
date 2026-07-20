# Stellaris Save Query Contract

## Parameters

`stellaris_save_query` accepts only the following bounded contract:

- `action`: `overview | list | get | search | compare`
- `dataset`: `economy | colonies | planets | fleets | ships | research | diplomacy | countries | wars | galaxy | systems | starbases | leaders | situations | points_of_interest`
- `source`: `auto | save | live`; defaults to `auto`
- optional `id`, `query`, `game_date`, `compare_to`, `limit`, and `cursor`
- optional controlled `filters`: `owner_id`, `system_id`, `parent_id`, `min_value`, `max_value`, `sort_by`, and `order`

There is no SQL, database-path, file-path, field-expression, or unrestricted filter parameter. The default page size is 20, the maximum is 100, and serialized tool output is capped at 32 KiB.

## Actions

- `overview`: index identity, campaign/player identity, counts by dataset, and a compact current summary. Start here when the question spans domains.
- `list`: a filtered, sorted page from one dataset.
- `get`: exact entity lookup by `id`.
- `search`: case-insensitive lookup by entity ID, readable name, or localization key. Follow with `get` for full available detail.
- `compare`: entity additions, removals, and changed projected fields between indexes. By default it uses the preceding retained index; `compare_to` selects a retained game date.

## Datasets

- `economy`: country stockpiles, monthly balance/income, and economic projections.
- `colonies`: colony population, housing, jobs, unemployment, stability, amenities, crime, buildings, districts, and queues when present.
- `planets`: planet identity, owner/controller, system, class, size, designation, deposits, and colony linkage.
- `fleets`: owner, location, military power, role, status, ship count, and ship IDs when present.
- `ships`: fleet, design, size, owner, location, power, hull, armor, and shields when present.
- `research`: completed technologies, alternatives, and live category progress/output when available.
- `diplomacy`: bilateral relations, opinions, trust, pacts, federation, vassal, and galactic-community projections when present.
- `countries`: identity, player/AI status, capital, authority, government, origin, ethics, civics, personality, and power metrics.
- `wars`: participants, start date, war goal, and outcome/state when present.
- `galaxy`: galaxy-level settings and structural summary.
- `systems`: names/localization keys, coordinates, owner, star, and hyperlanes.
- `starbases`: owner, system, level, military power, modules, and buildings.
- `leaders`: country, class, level, age, traits, and assignment.
- `situations`: owner, type, stage, progress, and target.
- `points_of_interest`: megastructures, archaeological sites, and astral rifts, including owner, system, type, stage, and progress.

Unknown mod fields are safely skipped unless they match a projected field; unresolved names retain their original localization key.

## Source Semantics

- `save` always uses the selected immutable save index.
- `live` is supported only for projected mutable domains and returns `live_source_unavailable` instead of silently falling back.
- `auto` uses live mutable fields only when profile/campaign binding matches and the live game date is not older than the selected save. Structural fields and complete entity detail remain save-backed.
- `source`, `domain_sources`, and each row's `field_sources` describe what was actually returned. A warning means data was not mixed.

## Status and Pagination

Important statuses include `ready`, `ready_with_previous_index`, `building`, `index_missing`, `index_version_missing`, `compare_version_missing`, and `live_source_unavailable`.

Use `pagination.next_cursor` unchanged in the next call. A null cursor means the result is complete for that query. If `truncated` is true, narrow the request or retrieve a specific entity; never assume the omitted portion is empty.
