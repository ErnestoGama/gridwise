# 0010. Alert explanations with evidence checks

- **Status:** Accepted
- **Date:** 2026-12-11

## Context

Operators see an alert's numbers (ADR 0006–0008) but often want them put into
a few plain sentences: what was unusual, when, against what, and how much of
the day could be judged. A language model can write that, but it can also
invent numbers, cite things that do not exist, follow instructions hidden in
its input or claim a fault the data does not show. The MVP must work without
API keys or network (CI, demo) and must never let model output change domain
data.

## Decision

1. **Facts first.** The API builds the evidence from stored numbers only and
   numbers it `E1`, `E2`, …: `E1` the anomaly (kind, severity, local date,
   zone, local start/end, reading count, observed/expected/upper kWh, ratio),
   `E2` the coverage of the day (expected, compared, unknown and excluded
   readings, how many readings are in the evidence and how many were left
   out), then one item per stored reading inside the anomaly with the
   baseline slot it was compared with (weekday/weekend and minute on the clock
   of the evaluation's zone; `unknown` when the slot has no statistics, never
   zero). At most 96 readings go in. No names, notes or other typed text are
   sent. The evidence is canonical JSON (sorted keys) with a SHA-256 digest.
2. **Replaceable adapter.** `IExplanationModel` gets the versioned prompt
   (`alert-explanation.v1`) and the evidence and returns raw text plus token
   counts. `Ai:ExplanationModel` selects `mock` (default: deterministic,
   offline, follows the prompt's rules, tokens estimated as characters ÷ 4)
   or `off`. A hosted adapter can be added behind the same interface.
3. **Every reply is checked before anything is stored or shown.** The reply
   must be exactly `{"summary", "points": [{"text", "evidence"}]}`: no other
   or repeated fields, 1–6 points, 1–5 distinct citations per point, only IDs
   that exist, text ≤ 400 (summary) / 300 (point) characters without control
   or invisible format characters, non-ASCII digits or links. Every number in
   a point must appear in the evidence that point cites; every number in the
   summary in evidence cited by some point (compared by value, so `01:00`
   matches `1` and `0`, `8.50` matches `8.5`). Where the text says what a
   number is, it must be that: an amount followed by `kWh` must equal a cited
   energy value (never an `unknown` slot, a count or a date), a clock time
   `HH:MM` must equal a cited time, and nothing may be written as negative.
   Without this the `00` of a cited `03:00` would let a reply call an unknown
   usual level "0 kWh". Any issue refuses the whole
   reply: `502 model_output_invalid` with the issue codes and paths, nothing
   stored, the codes logged.
4. **Drafts, stored once.** Accepted replies are stored in
   `alert_explanations` as `draft` with the evidence, its digest, model name
   and version, prompt version, tokens and who asked. One draft per alert,
   evidence digest, model and prompt (unique index): the same question over
   the same facts returns the stored draft (`200`, `created: false`) without
   calling the model, also under concurrent requests. Rows are append-only
   (trigger). The response adds a fixed caveat: a draft for a person to
   check, not a confirmed fault or an instruction.
5. **Bounded cost.** Each organization may spend `Ai:DailyTokenBudget`
   tokens (default 20,000) per UTC day; once used up new drafts are
   `429 budget_exceeded` (stored drafts are still returned). An unreachable,
   failing or switched-off model is `503 model_unavailable`; only the
   exception type is logged.
6. **Who.** Every member can read alerts, so operators and above can ask for
   and read explanations of their organization's alerts; other
   organizations' alerts are not found.

## Consequences

- The explanation can only restate evidence; it cannot add a cause. The
  alert's own rule-based `explanation` stays the reference.
- Late readings or a recomputed baseline change the evidence digest, so the
  next request writes a new draft next to the old one.
- Review (accept/dismiss) and a web screen come later; the `status` check
  will gain their values with a migration.

## Alternatives considered

- **Free text from the model.** Easy to show, impossible to check; a typed
  shape with citations lets the API refuse invented numbers and IDs.
- **Store refused replies.** Useful for tuning, but they may hold whatever
  the model produced; only the issue codes are logged.
- **Send the raw readings table.** Simpler, but larger and without the
  baseline the alert was judged against; the evidence pairs each reading with
  its slot.
