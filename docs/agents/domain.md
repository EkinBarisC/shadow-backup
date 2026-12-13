# Domain Docs

How the engineering skills should consume this repo's domain documentation when exploring the codebase. This repo is **single-context**.

## Before exploring, read these

- **`CONTEXT.md`** at the repo root: the glossary (ubiquitous language) for code, docs, UI copy and issues. Where other skills say `GLOSSARY.md`, use this file.
- **`docs/adr/`**: read ADRs that touch the area you're about to work in. `docs/adr/README.md` lists them.

If a file you expect doesn't exist, **proceed silently**. Don't flag its absence; don't suggest creating it upfront. The `/domain-modeling` skill creates or updates these when terms or decisions actually get resolved.

## File structure

```
/
├── CONTEXT.md        ← glossary
├── docs/adr/         ← architecture decisions (0000-template.md for new ones)
└── src/
```

## Use the glossary's vocabulary

When your output names a domain concept (in an issue title, a refactor proposal, a hypothesis, a test name), use the term as defined in `CONTEXT.md`. Don't drift to synonyms the glossary explicitly avoids.

If the concept you need isn't in the glossary yet, that's a signal: either you're inventing language the project doesn't use (reconsider) or there's a real gap (note it for `/domain-modeling`).

## Flag ADR conflicts

If your output contradicts an existing ADR, surface it explicitly rather than silently overriding:

> _Contradicts ADR-0012 (local state in SQLite), but worth reopening because…_
