# Stellaris Knowledge Query Contract

## Source model

The tool indexes every top-level `*.json` file in `D:\Stellari\Wiki` by default. The desktop host sets `STELLARIS_KNOWLEDGE_PATH` from the configured/installed Wiki location; direct launches may set it independently. Source JSON remains read-only; generated indexes live under `parsed/indexes` and refresh automatically when source size or modification time changes.

- `stellaris_game_data.json`: exact extracted entities. IDs begin with `game-data/`, such as `game-data/technologies/tech_colossus`.
- `stellaris_unified_fixed.json`: explanatory topics and nested sections. IDs begin with `unified/`, such as `unified/war/common_effects`.
- Additional JSON files are indexed as generic topics using their filename stem as the ID prefix.

## Request

`action` is required:

- `overview`: return source metadata, knowledge game version when present, document counts, and available datasets.
- `search`: require `query`; split up to eight whitespace-separated terms and require every term to match the indexed text.
- `list`: enumerate documents, usually constrained by `dataset`, `source_file`, or `kind`.
- `get`: require an exact `id` returned by search or list.

Optional constraints:

- `dataset`: top-level JSON key, for example `technologies`, `buildings`, `war`, `economy`, or `weapon_components`.
- `source_file`: basename only; paths and directory separators are rejected.
- `kind`: `entity | topic | section | item | metadata`.
- `limit`: default 10, maximum 50.
- `cursor`: opaque pagination value returned as `next_cursor`.

## Response

Every successful response includes:

- `index_fingerprint`, `indexed_at`, and source filenames with modification dates.
- `data` containing bounded documents with `id`, `source_file`, `dataset`, `kind`, `name`, `path`, and `data`.
- `pagination` for search/list/get and `warnings` for stale fallback or truncation.

The serialized tool response is capped at 32 KiB. If `truncated` is true, narrow the dataset, use a returned ID, or search for a more specific nested section. Missing results mean only that the current indexed sources did not match; they do not prove the game lacks the concept.

## Selection guide

- Exact technology/building/component stats: search the plural entity dataset, then get the `game-data/...` ID.
- General mechanics or strategy explanation: search the unified topic and nested sections.
- Discover valid topics: overview, then list by dataset or kind.
- Current game values or ownership: do not use this tool; use `stellaris_save_query`.
