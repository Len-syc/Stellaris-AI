---
name: query-stellaris-save
description: Query the active Stellaris campaign through the bounded stellaris_save_query tool. Use for questions about economy, colonies, planets, fleets, ships, research, diplomacy, countries, wars, galaxy structure, systems, starbases, leaders, situations, points of interest, or changes between indexed saves.
---

# Query Stellaris Save

Use `stellaris_save_query` as the only campaign-data access path. Never read `.sav` files, SQLite databases, parsed JSON, snapshots, manifests, or index files directly.

## Workflow

1. For broad or diagnostic questions, call `overview` first.
2. For a named entity whose exact indexed name or ID is uncertain, call `search`, then `get` with the returned ID.
3. Use `list` for collections. Respect `next_cursor` and request additional pages only when needed.
4. Use `compare` for changes or trends. It compares the selected index with the previous index unless `compare_to` is supplied.
5. Default to `source=auto`. Use `save` when the user asks for the saved state specifically and `live` only when they explicitly need the latest supported live field.

Keep limits narrow: begin with the default 20 and never exceed 100. Narrow by dataset, ID, search text, owner, system, parent, or value range before requesting more pages.

## Answer Requirements

- State the save game date and actual source returned by the tool.
- Distinguish save fields from live fields when the result reports `save+live` or field-level sources.
- Surface campaign mismatch, stale data, parsing, truncation, and missing-index warnings.
- Treat missing data as unknown. Do not infer that an absent entity, treaty, technology, or metric does not exist when the response is truncated or not fully paged.
- Do not expose local database paths or ask for arbitrary SQL.

Read [references/query-contract.md](references/query-contract.md) when selecting datasets, filters, sources, or interpreting status and pagination fields.
