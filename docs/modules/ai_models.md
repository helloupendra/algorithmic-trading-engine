# Which model each AI agent uses

As of 1 Jan 2027. Every agent belongs to a tier, and the tier names its models in order: the first one is asked, and
the next one only when it does not answer. How the calls are made is in [AI workspace & agents](ai.md).

## The hard decisions: Claude Opus 5.6

Then Opus 5.5, then Sonnet 5.5. This is the Judge tier.

| Agent | Why it is here |
| --- | --- |
| Desk Assistant | Answers the owner's questions with the desk's tools |
| Trade Reviewer | Judges a run against its written specification |
| Incident Explainer | Finds the likely cause of an incident; moved here from the Analyst tier on 1 Jan 2027 |
| Validator, Risk Memo | Check the AI Trader's plan before a paper order |
| AI Trader | Decides on its own paper account |
| Strategy Researcher | Puts research results into words |

## Reading and small repeated work: smaller models

| Tier | Models | Agents |
| --- | --- | --- |
| Analyst | Claude Sonnet 5.5, then Haiku 5.5 | Market Impact, Technical, Options/OI, Macro, Fundamental |
| Extract | Claude Haiku 5.5, then Sonnet 5.5 | News Analyst, Data Curator, Compliance Triage, Execution Reporter |

These stay on smaller models on purpose. News Analyst and Market Impact alone made 386 of the 461 answered calls of
31 Dec 2026. All agents share one subscription limit, so moving them to Opus would use about four times as much of it
and could leave the hard decisions waiting.

## Search and memory

Documents and agent memories are found by meaning with a small model on the server itself (`BAAI/bge-small-en-v1.5`).
It costs nothing and sends no text away. A new or changed document is embedded by the document indexer, which runs two
minutes after the API starts and every six hours after that.

## Checking it

The AI page's Calls tab shows the model that answered each call: for Claude, the one Claude Code reported, also when that
was not the model asked.
