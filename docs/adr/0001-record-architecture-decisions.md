# 0001. Record architecture decisions

- Status: Accepted
- Date: 2026-12-02

## Context

Shadow Backup is being rewritten from scratch. The design was settled in a structured design review that covered scope, storage format, security, UI and distribution. Those decisions need to outlive the conversation that produced them, and contributors and reviewers need to be able to see the reasoning.

## Decision

- Significant decisions are recorded as lightweight ADRs in `docs/adr/`, numbered sequentially and based on `0000-template.md`.
- Domain vocabulary lives in `CONTEXT.md` at the repository root.
- The on-disk repository format is specified in `docs/format.md`.

An accepted ADR is never edited to change its meaning. It is superseded by a new ADR.

## Consequences

- Every non-obvious choice has a written "why".
- Changing a decision costs one new ADR, which keeps churn visible.
