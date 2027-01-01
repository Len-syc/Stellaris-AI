---
name: query-stellaris-knowledge
description: Query indexed Stellaris rules and static reference data through the bounded stellaris_knowledge_query tool. Use for questions about game mechanics, technologies, buildings, resources, jobs, population, ethics, traits, ships, components, warfare, diplomacy systems, planets, megastructures, or other knowledge stored in the local Stellaris JSON knowledge base.
---

# Query Stellaris Knowledge


Use `stellaris_knowledge_query` as the only access path for the local knowledge base. Never read the raw JSON files under the configured Wiki / Knowledge directory (legacy default `D:\Stellari\Wiki`) or the generated SQLite index directly.

## Workflow

1. Call `overview` when the subject area or available dataset is unclear.
2. Call `search` with narrow English game terms. Translate a Chinese user term into likely official English terminology and try at most a few focused variants when needed.
3. Call `get` with the exact returned document ID when full details are needed.
4. Call `list` with `dataset`, `source_file`, or `kind` for a collection. Follow `next_cursor` only as far as the question requires.
5. Prefer the game-data entity source for exact IDs, costs, prerequisites, modifiers, and unlocks. Prefer the unified source for explanations and system-level mechanics.

Keep limits narrow. Start with the default 10 and never exceed 50.

## Evidence Boundaries

- Treat this tool as static reference knowledge, not current-campaign evidence.
- Use `stellaris_save_query` for current empires, economy, colonies, fleets, research progress, diplomacy, wars, and galaxy state.
- When a question combines rules and campaign state, query both tools and label which claim comes from which source.
- Preserve DLC, version, unknown-field, truncation, and stale-index uncertainty. Do not invent missing values.
- Mention the knowledge game version when metadata provides it and cite returned document names or IDs in the answer.

Read [references/query-contract.md](references/query-contract.md) when choosing actions, datasets, filters, IDs, or interpreting index metadata and pagination.
