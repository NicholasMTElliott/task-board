# Card Types and Child Generation

This guide covers how a card's type, priority and estimate are stored, and how `generationConfig` creates child cards with the right values to enter their pipeline.

## Type, priority and estimate are columns

Three facts about a card are special enough to have their own columns on `board_card` instead of living in free-form fields or labels:

| Column | Holds | Rules |
|---|---|---|
| `card_type` | The card's type key, such as `story` or `task` | Lower-case letters, digits, `_` and `-`, starting with a letter, up to 32 characters. `NULL` means the card is untyped. |
| `priority` | `P0` to `P9` | Upper-cased on the way in. Polling sorts by it using `polling.priorityOrder`. |
| `estimate` | A number of 0 or more | Up to 999999.99, two decimal places. Summed up the parent chain by `updateParentSum`. |

Why columns? When these lived in a `fields` json blob and a `type:` label, three problems kept showing up. A typo in a field name silently created a second priority. A label could be removed by hand and the card would quietly change kind. And every reader had to know which spelling the board used. A column with a check constraint turns all of those into an error at the moment of the mistake.

Everything that reads cards generically still works: filters, `copyFields`, `updateParentSum` and `--mode diagnose` see the three values under the names `type`, `priority` and `estimate` (any case), exactly as they saw fields before. Writers route by name: `setField`, `clearField`, `setFields` and `copyFields` send `type`, `priority` and `estimate` to their columns and everything else to `fields`. A bad value is an error for a person (the API answers 400) and a dropped value plus a warning for an agent-written ticket.

## Why discriminate card types?

Some workflows treat different kinds of cards differently: user stories get decomposed into tasks, tasks inherit priority from their parent story. The engine uses a card's type to:

- Enforce `allowedChildren` when generating children (a `story` may produce `task`; a `task` may produce nothing).
- Look up the parent's type rules.

An untyped parent has no restriction, so a board that never sets types behaves as before. A parent explicitly typed `task` refuses to generate children, and the refusal is recorded on the card as a `run` event with outcome `warning`.

## Declaring types

```json
"cardTypes": {
  "story": { "name": "User Story", "allowedChildren": ["task"] },
  "task":  { "name": "Task",       "allowedChildren": [] }
}
```

The key (`story`) is what is stored in `card_type`. `name` is for display. The older label-prefix and type-field settings are gone.

**There are no `type:*` labels.** Adding one (through the API, `addLabel`, or a generated ticket's labels) is refused with "Card type is a field now". A `label` filter on a `type:` value is a workflow error at load. Route on the column instead:

```json
{ "type": "field", "field": "type", "operator": "equals", "value": "story" }
```

## Creating cards with a type

- **The web board.** The New card form sends `type` (task, story or epic).
- **The API.** `POST /api/projects/{p}/cards` takes `type`. If the workflow declares `cardTypes`, the type must be one of its keys; with none declared, any valid key is accepted. A card created without a type is untyped. A `type:` label, a `type` or `estimate` key in `fields`, a bad priority in `fields.priority`, and an unknown type each get their own 400 message.
- **Generated children.** The step's `generationConfig.targetType` is the type key written to the child.

## Setting arbitrary fields on generated children

`GenerationConfig.setFields` is a literal field to value map applied to every child the step creates:

```json
"generationConfig": {
  "targetType": "task",
  "targetColumn": "Ready for Design",
  "linkToParent": true,
  "copyFields": ["priority"],
  "setFields": { "Activity": "Design" }
}
```

Merge order into the final `CreateCardRequest.FieldValues` (later wins):

1. `copyFields`: values read from the parent card's metadata (`priority` comes from the parent's column).
2. `estimate` from the `new-*.md` front matter.
3. `setFields`: literal values. **Wins on any key collision.**

Typed values are checked before the card is created. An invalid estimate or priority is dropped with a warning. A type that is not one of `cardTypes` is replaced by the default with a warning, so a typo in an agent's front matter never blocks the whole batch.

Typical use of `setFields`: stamp a stage-discriminator field (`Activity`, `Stage`) so the child is immediately picked up by the matching state's filter on a shared column.

## Adding dependencies when creating tickets

Agents can declare hard sequencing constraints in any `new-*.md` ticket file. This works for structured story decomposition and for incidental tickets created during design, implementation, review, or QA.

```markdown
---
title: Add API endpoints
estimate: 2
blockedBy:
  - create-database
  - "#123"
blocks:
  - follow-up-cleanup
---

## Context

This task depends on the database task.
```

`blockedBy` means the new ticket cannot start until the referenced card is satisfied. `blocks` means the referenced card cannot start until the new ticket is satisfied.

References may be:

- A same-batch slug, such as `create-database`, matching another `new-create-database.md` file from the same step.
- An existing ticket number, such as `#123` or `123`.
- `current`, meaning the source card the agent is working on.

Use dependencies only for hard sequencing. Do not use them for related context, preferred order, or "nice to do first" work.

When `dependencyPolicy.enabled` is true, polling skips blocked cards and selects the next available card. Direct agent and merge runs refuse blocked cards without moving them.

## Validation

`--mode validation` checks the workflow file when it loads:

- Every `cardTypes` key matches the type rule above.
- No `label` filter, `addLabel` or `removeLabel` uses a `type:` value.
- `setField`, `setFields`, `clearField` and field filters on `type`, `priority` or `estimate` use legal literals, and type values are `cardTypes` keys (after lower-casing).
- `polling.priorityOrder` entries look like `P0` to `P9`.

## Migrating an older board

Migration V36 converted existing data once: the first `type:*` label (or a `type` field) became `card_type` and the label was removed; `priority` and `estimate` fields became their columns. Values that did not parse were dropped, and the migration printed a notice for each. Cards that never had a type are untyped.
