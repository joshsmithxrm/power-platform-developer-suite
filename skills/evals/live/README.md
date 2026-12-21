# Live (behavioral) evals

The static suite (`evals/check_skills.py`) proves the skills only *cite* real
commands and flags. This suite measures the other half: given a real task, does
an agent that has the skills loaded actually **load the right skill** and
**route PPDS correctly** — instead of inventing a flag or reaching for `pac`?

It mirrors the approach Microsoft's Dataverse-skills package uses for its
LLM-judged scenario evals: per-skill task prompts with `SKILL_LOADED`,
`CONTAINS` / `NOT_CONTAINS`, and `semantic` assertions at priority levels.

```
evals/live/
  scenarios/<skill>.json   one scenario file per skill (the test cases)
  run_live_evals.py        runner: drive agent -> assert -> aggregate by priority
  drivers.py               AgentRun + ClaudeCodeDriver (headless `claude -p`)
  judge.py                 `semantic` judge — drives the same `claude` CLI (no API key)
  _selftest.py             offline harness test + scenario validation (no CLI)
  schema.md                the scenario-file schema
```

## What runs where

Run these commands from the package root (`cd skills` in the product checkout).

| | When | Needs | Cost |
|--|------|-------|------|
| `_selftest.py` | offline check | nothing | free |
| `run_live_evals.py` | manual, locally | `claude` CLI (a Claude Code subscription is enough — agent **and** judge use it; no API key) | billed |

`_selftest.py` tests the parser and assertion engine. It checks positive
command and tool assertions against `captured-help/`. Negative assertions
can deliberately name invented commands and flags.

## Running the billed suite locally

```bash
npm install -g @anthropic-ai/claude-code   # then `claude` once, logged into your subscription
python evals/live/run_live_evals.py                # all skills
python evals/live/run_live_evals.py --filter ppds-query
python evals/live/run_live_evals.py --list         # list scenarios, run nothing
```

Both the agent under test and the semantic judge run on your authenticated
`claude` CLI — **no Anthropic API key**. Degrades gracefully: no `claude` on
PATH → the whole suite is **skipped** (exit 0), and the `semantic` judge skips
the same way while the deterministic assertions still run.

### How it stays safe

The driver stages the skills in a temporary directory and requests plan
mode by default. The suite judges proposed commands. Plan mode and a
temporary directory alone do not isolate local accounts, settings or tools.
Use an authorized, isolated host without Dataverse access for a billed run.
Keep private inputs out of prompts and transcripts.

### Knobs (env)

| var | default | meaning |
|-----|---------|---------|
| `PPDS_LIVE_MODEL` | `opus` | model passed to `claude --model` |
| `PPDS_LIVE_PERMISSION_MODE` | `plan` | `claude --permission-mode` |
| `PPDS_LIVE_MAX_TURNS` | `12` | `claude --max-turns` |
| `PPDS_LIVE_TIMEOUT` | `240` | per-scenario wall-clock seconds |
| `PPDS_JUDGE_MODEL` | `sonnet` | model the semantic judge passes to `claude --model` |

## Priority levels

A failing **P1** assertion fails the run (exit 1) — these are the load-bearing
routing facts. **P2 / P3** are reported but non-fatal (nuance the agent should
get, but that shouldn't gate CI). See `schema.md` for the full assertion spec.

## Adding a scenario

Edit the relevant `scenarios/<skill>.json` (schema in `schema.md`), then run
`python evals/live/_selftest.py` — it will reject any assertion that references
a command or flag not in the captured surface before you ever spend a token.
