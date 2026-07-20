---
name: query-stellaris-wiki
description: Query the locally indexed Stellaris Wiki for encyclopedic explanations, mechanics, technologies, buildings, ships, diplomacy, warfare, and other reference topics. Use when the answer needs Wiki context or cited page excerpts; use stellaris_save_query for current campaign state and stellaris_knowledge_query for exact structured game data.
---

# Query Stellaris Wiki

Use `stellaris_wiki_query` as the only access path to the local Wiki corpus. Never read the XML export, SQLite index, HTML pages, or large generated files directly.

## Workflow

1. Call `overview` when the subject or indexed scope is unclear.
2. Call `search` with a focused Chinese or English term when the page name is uncertain.
3. Call `get` with the exact `id` returned by search when section text is needed.
4. Call `list` for collections and follow `next_cursor` only as far as the question requires.
5. Use the smallest useful result set. Start with the default limit of 10 and never exceed 50.

## Source selection

- Use `stellaris_wiki_query` for explanatory Wiki text and page context.
- Use `stellaris_knowledge_query` for exact game-data IDs, costs, prerequisites, modifiers, and structured mechanics.
- Use `stellaris_save_query` for the active campaign's empires, planets, economy, fleets, research, diplomacy, wars, and dates.
- When combining sources, label which claims came from the Wiki, static game data, or the save.

## Answer requirements

- Include the returned page title, Wiki URL, and revision timestamp for Wiki-supported claims.
- State when the indexed Wiki is missing, building, stale, truncated, or based on a previous revision.
- Treat absent results as unknown; do not infer that a mechanic or page does not exist from a narrow or truncated search.
- Do not present Wiki rules as proof of the current campaign state.

Read [references/query-contract.md](references/query-contract.md) when selecting actions, namespaces, sections, pagination, or interpreting index status and citations.
