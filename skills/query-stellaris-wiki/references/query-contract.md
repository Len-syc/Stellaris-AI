# Stellaris Wiki Query Contract

## Corpus

The tool indexes the latest revision of MediaWiki XML pages in the selected data root’s `source` subdirectory (legacy default `D:\Stellari\Wiki\source`). The desktop host supplies `STELLARIS_WIKI_PATH`; direct launches may override it. It includes namespaces `0` (正文), `10` (Template), and `828` (Module). Talk, user, category, file, history, and special pages are excluded.

The source export and generated SQLite files are read-only inputs to the Agent. The Agent must not open them directly.

## Actions

- `overview`: return index status, fingerprint, source revision, page/chunk counts, and namespaces.
- `search`: require `query`; return bounded matching section excerpts. Chinese and English substrings are supported.
- `list`: enumerate pages, optionally constrained by `namespace` and exact `section`.
- `get`: require the exact page `id` returned by search/list. Optionally constrain by `section`.

Optional parameters are `namespace`, `section`, `limit`, and opaque `cursor`. The default limit is 10; the maximum is 50. Always follow `next_cursor` when a complete list is required.

## Result and source fields

Results include `index_fingerprint`, `indexed_at`, `status`, warnings, and pagination. Wiki page results include:

- `id` / `page_id`
- `title`
- `section` or `sections`
- `snippet` or bounded section text
- `url`
- `revision_id`
- `revision_timestamp`

The index keeps raw wikitext and template/module dependency metadata locally, but the query tool returns bounded readable excerpts rather than the raw page or full export.

## Status and limitations

`knowledge_missing` means no XML export was found. `building` means a new export is being indexed and the previous ready index may be returned. `ready_with_previous_index` or an index warning means the latest build failed or is still pending; state that uncertainty in the answer.

The importer does not perform full MediaWiki template expansion or execute Lua modules. Template and module pages are indexed as their own reference pages, and unresolved references must not be silently treated as expanded content.
