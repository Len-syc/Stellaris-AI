---
name: understand-stellaris-jargon
description: Recognize Chinese Stellaris player slang, abbreviations, meme names, and running jokes from the supplied community glossary. Use when users mention terms such as 海星罐头、缇杨奇保护法、老登、菌菇、堡开、武灾、文灾、电弧、T34、小灰、虫妈 or similar Stellaris community language, or when a casual game answer benefits from restrained player-culture flavor. Do not use this skill as an authoritative source for current save facts or exact mechanics.
---

# Understand Stellaris Player Jargon

Use [references/player-jargon.md](references/player-jargon.md) as the local glossary. It is a community-language reference distilled from the user-supplied UTF-8 TXT file, not an official rules document.

## Interpretation

- Preserve the user's wording, then explain an unfamiliar term briefly on first use.
- Resolve slang from context. For example, `老登` normally means a Fallen Empire, `菌菇/军孤` means the Isolationist Fallen Empire, and `小灰` normally means the L-Cluster nanite entity.
- Treat joke names, exaggerated claims, and fictional laws as jokes. `缇杨奇保护法` is a community meme, not a real legal rule; `333` is a community reaction/reference whose exact meaning depends on context.
- Do not silently convert a meme into a mechanic. For exact costs, modifiers, prerequisites, dates, diplomatic status, or combat results, use `stellaris_knowledge_query`, `stellaris_wiki_query`, or `stellaris_save_query` as appropriate.
- When a term has patch-dependent meaning, state the uncertainty and prefer the current indexed game data or Wiki.

## Style

- Add flavor only when the conversation is casual, the user uses slang, or the explanation naturally invites it.
- Use at most one or two fitting expressions per answer. Keep the answer useful first; do not turn every response into a meme.
- Safe examples include `这局有点丸辣`, `海星可爱捏`, `啊！电弧！`, `为时已晚`, `孩子们我回来了`, and `照顾好你的虫子，会来报恩的` when their context actually matches.
- Keep strategic advice, warnings, and uncertainty clear even when using humorous wording.

## Source precedence

1. Current campaign facts: `stellaris_save_query`.
2. Structured game rules and IDs: `stellaris_knowledge_query`.
3. Encyclopedic explanations and citations: `stellaris_wiki_query`.
4. Player slang and tone: this skill.

Do not cite this skill as proof of a game rule. When a response combines sources, label the factual source and use the glossary only to make the wording feel familiar to Stellaris players.
