# AI workspace

The desk's hosted language models live on one console page. The page shows:

- which agents exist and which are built;
- the model chain each agent walks;
- when each agent was last called;
- every call it made, in full;
- the owner's own questions, streamed.

All fifteen agents are built (owner, 10 Oct 2026: every AI agent built and on):
- the **Desk Assistant**, which the owner asks and which reads the desk through read-only tools (Phase 2), and from
  12 Oct may propose five actions that code carries out only after the owner's PIN
  ([Actions (with a PIN)](#actions-with-a-pin));
- three scheduled, advisory agents from Phase 3: the **Trade Reviewer**, the **News Analyst** and the
  **Incident Explainer**;
- four desk analysts from Phase 4 (10 Oct): the **Technical**, **Options/OI**, **Macro** and **Fundamental Analysts**
  ([The desk analysts](#the-desk-analysts-phase-4));
- three from Phase 4 that word what code measured, on from the start: the **[Data Curator](#data-curator)**, the
  **[Compliance Triage](#compliance-triage)** and the **[Strategy Researcher](#strategy-researcher)**;
- the [AI Trader](ai_trader.md), and from 10 Oct the three checks around its live paper orders: the **Validator**, the
  **Risk Memo** and the **Execution Reporter** ([below](#the-checks-around-the-ai-trader));
- from 16 Nov the sixteenth, the **[Market Impact Analyst](#market-impact-analyst)**: every new headline rated for how
  much it can move NIFTY, around the clock, the big ones told by Ira in Hinglish.

None is left planned. The page still shows each agent's phase, so it reads as the whole plan and not just
what runs. The owner can talk with each built agent, the [AI Trader](ai_trader.md) included, not only the Desk
Assistant ([Talking to the agents](#talking-to-the-agents)).

- Console: **AI**, admin only:
  - `/ai`: overview;
  - `/ai/assistant`;
  - `/ai/agents`;
  - `/ai/models`;
  - `/ai/calls`;
  - `/ira`: Ira on the owner's phone, outside the console's chrome ([Ira on the phone](#ira-on-the-phone)).
- Code: `src/AlgoTrading.Infrastructure/Ai/`, `src/AlgoTrading.Api/Controllers/AiController.cs`,
  `src/AlgoTrading.Api/Services/AiAgents/`.
- Tables: `ai_calls`, `ai_reports`; `regulatory_circulars` and `compliance_follow_ups` for the Compliance Triage.

## External processing

Hosted AI sends questions and selected context to the configured provider. Tool results can include
run/trade summaries, strategy descriptions and document excerpts. Voice and embeddings have their own
outbound paths. AI → Models shows configured providers; AI → Calls shows audited calls.
See [Self-hosting and external integrations](external_integrations.md) for data categories, controls
and retention limits. Disabling one provider or the scheduler does not disable every AI path.

## Ground rules

- **Owner and admins only.** The models run on NVIDIA's free hosted endpoint (build.nvidia.com). Its terms cover
  development, testing, research and evaluation. Serving traders would be production use, so every endpoint is
  `AdminOnly`.
- **No model holds an order tool.** Nothing in the live trading path waits on a model. The Desk Assistant may *propose*
  five actions on the paper desk (stop or start a strategy run, square off manual-book positions, close everything open
  in an account, switch an AI agent);
  code resolves the target, waits for the owner's PIN, and carries it out as his own click would
  ([Actions (with a PIN)](#actions-with-a-pin)). No model can place a broker order.
- **The key is not returned to the browser.** It sits in the server's `.env` as `NVIDIA_API_KEY`. The desk writes it into
  `appsettings.Local.json` on each deploy (`scripts/_gen_local_settings.py`), and it is sent only in the provider's
  `Authorization` header. The browser learns `keyConfigured: true` and nothing more. Every stored text is scrubbed
  of it as a second layer.
- **Amazon Bedrock has no key at all.** Claude there (off by default) and the open models there (on by default) sign
  with the server's own AWS role; no AWS credential is in the repo, the settings or `.env`
  ([Providers](#providers-nvidia-and-amazon-bedrock)).
- **Text a model reads is data, not instructions.** This matters from Phase 3, when agents read news and filings.

## What it costs

`GET /api/Ai/costs?days=7` answers the rupees per agent and per IST day, with each day's total. `/ai` shows today's
total and the table; `/ai/calls` shows the same table and what each call added.

| Who answered | What is shown |
|---|---|
| `claude-code:` (the owner's Claude subscription) | ₹0 extra: the monthly fee is paid whatever the desk asks |
| NVIDIA (`owner/model`) | ₹0: the free tier |
| Bedrock (`bedrock:`, `bedrock-oss:`) | an estimate from the list prices in the settings, in rupees at the latest recorded USDINR close |
| Any other paid service, or a model with no price in the settings | "not known", never ₹0 |

Cached input tokens are counted at the full input price, so an estimate is never below the bill (`AiCosts`).

## Tiers and chains

A tier is an ordered chain of models. When a model fails, the call moves to the next one. A model fails when it:

- times out;
- answers 429 or 5xx, or any other 4xx (a model withdrawn from the free tier answers 404);
- breaks off mid-stream;
- answers with nothing.

Whatever that model had streamed is dropped. An answer is never half one model's and half another's.

A refusal for capacity is treated differently. This covers "Service temporarily overloaded", 429, 502 and 503
when they come back at once. The same model is asked once more after `Ai:CapacityRetrySeconds` (2 s) before the
chain moves on. On 30 Sep both Nemotrons refused like this for moments at a time, while the next model in the chain
queued for 90 s.

In a question with several rounds, a model is left out of the later rounds only if its failure cost a long wait
(`Ai:SlowFailureSeconds`, 10 s). A model that refused at once is asked again in the next round.

### Model health: routing around a queue

Across questions, the desk learns from its own calls which models are answering (`AiModelHealth`).

- **Cooling.** A model cools in two cases: its failure cost a long wait, or it failed twice in a row. The first
  cooling lasts 10 minutes, then 20, 40, and at most 60 if it keeps failing.
- **Order.** While cooling, it is asked after its chain's healthy models. It is never dropped: when every healthy
  model fails, a cooling one is still asked.
- **Healing.** One answer makes it healthy again.
- **Probe.** `AiHealthProbe` asks each model whose cooling ended one tiny question through the gateway (agent
  `model-test`, source `health`, on the Calls tab), so a recovered model is back in its place before a person's
  question has to find out.
- **Restart.** At start the probe replays the last half hour of calls, so a deploy does not forget which models were
  queueing.
- **Where to see it.** The overview, the models list and `GET health` show each model's state: healthy, failed,
  cooling (with an until time) or unknown.

| Tier | Chain (first model first) | For |
| --- | --- | --- |
| Judge | Nemotron 3 Ultra → Nemotron 3 Super → Kimi K3 | The hardest reasoning, few calls a day |
| Analyst | Kimi K3 → Nemotron 3 Super → GLM-5.3 | Reading data the code computed |
| Extract | DeepSeek V4.1 Flash → Nemotron 3 Super → Nemotron 3.5 Lightning | High volume, strict JSON |
| Embed | Nemotron 3.5 Embed 1B, until the re-embedding moves it ([Embeddings](#embeddings)) | Search in the docs and memory (vectors, not answers) |

The owner can change a tier's chain, or give one agent its own chain, from the Models and Agents tabs. The change is
stored in `system_settings` under `ai.`. The defaults are in `AiCatalog` and match `core/llm.py`'s `DEFAULT_CHAINS`,
which Python scripts use directly. `AiSettingsTests` fails if the two drift.

These are NVIDIA's chains. While Claude on Bedrock is off and the open models there are on (the default), each chat
tier walks four open models on Bedrock instead, and NVIDIA is not asked ([Open models on Bedrock](#open-models-on-bedrock)).
The embeddings go their own way ([Embeddings](#embeddings)).
With Claude on, every tier is Claude ([Providers](#providers-nvidia-and-amazon-bedrock)).

### Latency on the free tier (measured 30 Sep, ~16:30 IST)

| Model | "Reply OK", streamed |
| --- | --- |
| Nemotron 3 Ultra | 1.2 s (a real question: first token 1.6 s, done in 3 s) |
| Nemotron 3 Super | 1.0 s |
| Kimi K3 | 78 s |
| GLM-5.3 Flash | 48 s |
| GLM-5.3 | no first token in 90 s (159 s unstreamed) |
| DeepSeek V4.1 Flash | no first token in 90 s (none in 170 s unstreamed) |
| Nemotron 3.5 Lightning | no first token in 90 s (none in 170 s unstreamed) |

Measured again at 18:46 IST:

| Model | Result |
| --- | --- |
| Ultra | 0.9 s |
| Super | 1.1 s |
| Lightning | 74 s |
| GLM-5.3 Flash | 85 s |
| Kimi K3, DeepSeek V4.1 Flash and GLM-5.3 | No response headers at all in 100 s |

Around 17:30 Ultra twice answered "Service temporarily overloaded".

The free endpoint queues the other vendors' models behind demand, and NVIDIA publishes no limits for it. A model in
the queue can cost the full first-token limit before it hands over. So since 30 Sep **Nemotron 3 Super is every
tier's first fallback**; `core/llm.py` keeps the same chains. The Models tab's **Test** button measures latency at any
time, and each test is kept in the call log.

## Providers: NVIDIA and Amazon Bedrock

A model's id names who serves it:

| Id | Provider | Asked through |
| --- | --- | --- |
| `vendor/model`, such as `nvidia/nemotron-3-super-120b-a12b` | NVIDIA build (NIM API) | `NvidiaChatClient`: the OpenAI-style `/chat/completions`, streamed, with `NVIDIA_API_KEY` |
| `bedrock:` and a Bedrock model id, such as `bedrock:anthropic.claude-opus-5-5` | Amazon Bedrock | `BedrockClaudeClient`: Anthropic's SDK (`Anthropic.Bedrock`), the Messages API at `bedrock-mantle.{region}.api.aws/anthropic/v1/messages`, streamed, signed with the server's AWS role |
| `bedrock-oss:` and a Bedrock model id, such as `bedrock-oss:moonshotai.kimi-k2.5` | Amazon Bedrock (open models) | `BedrockOpenChatClient`: the OpenAI-compatible `/chat/completions` at `bedrock-mantle.{region}.api.aws/v1/chat/completions`, streamed, each request signed with SigV4 |
| `claude-code:` and a Claude model id, such as `claude-code:claude-sonnet-5-5` | Claude Code (the owner's sign-in) | `ClaudeCodeChatClient`: the Claude Code CLI on the server (`claude -p`), one run per step, no tools of its own ([Claude Code](#claude-code)) |

`NvidiaChatClient` and `BedrockOpenChatClient` share one OpenAI-compatible client (`OpenAiCompatibleChatClient`): the
request, the stream, the tool calls and the usage are read the same way; only the endpoint, the authorization and the
meaning of a refusal differ.

`AiChatRouter` picks the client for each model, so one chain can name all three and fall back from one to another. A
model whose provider cannot be asked now is **skipped**: it is an attempt with its reason, for example `skipped:
Amazon Bedrock is off (Ai:Bedrock:Enabled is false)`, that took no time. A skip is not a fallback, and it does not
touch the model's health. A call left with nothing to ask is refused (503).

The Claude models a chain may name (Bedrock's Messages API has no model list, so the desk keeps its own, in
`AiCatalog.BedrockModels`): Claude Fable 5.1, Opus 5.5, Sonnet 5.5, Haiku 5.5, Opus 4.8, Sonnet 5 and Haiku 4.5, each as
`bedrock:anthropic.claude-…`.

### Settings

`Ai:Bedrock`:

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Off: nothing calls AWS, and the chains are NVIDIA's. On: every chain is Claude (below). |
| `Region` | `us-east-1` | Where Claude, Titan and the open models are asked. Mumbai's Messages API answered "model does not exist" for these models on 10 Oct. The model ids carry no region prefix; the Global endpoint type routes across regions at no premium. |
| `EffortByTier` | judge `high`, analyst `high`, extract `low` | Claude's `output_config.effort`. A model's test from the Models tab asks at `low`. |
| `MinMaxTokens` | 16,000 | The fewest tokens a Claude answer may use: its thinking counts against the limit, and a caller's limit was set for the answer alone |
| `EmbeddingModel` | `amazon.titan-embed-text-v2:0` | What the re-embedding switches search and memory to where the desk's own model is not installed ([Embeddings](#embeddings)) |
| `EmbeddingDimensions` | 1024 | Titan's vector size: 1024, 512 or 256 |
| `Prices` | Anthropic's list prices | US dollars per million tokens, for the cost of an answer; Bedrock bills per AWS's own price page |

On the server they come from `.env`, written into `appsettings.Local.json` on each deploy like the NVIDIA key:
`AI_BEDROCK_ENABLED=true` and, to move it, `AI_BEDROCK_REGION`. Nothing else about AWS goes in `.env`.

### While Bedrock is on, every chain is Claude

Owner, 10 Oct 2026: every answer comes from Bedrock, the most capable model first, cost no issue.

| Tier | Chain | Effort |
| --- | --- | --- |
| Judge | Claude Fable 5.1 → Claude Opus 5.5 | high |
| Analyst | Claude Opus 5.5 → Claude Sonnet 5.5 | high |
| Extract | Claude Sonnet 5.5 → Claude Haiku 5.5 | low |

- A tier the owner never changed walks this chain (`AiTierDef.BedrockChain`).
- A chain the owner set, for a tier or an agent, keeps only its Bedrock models. One with none walks the tier's
  Bedrock chain.
- The stored chains are not touched, so switching Bedrock off brings the NVIDIA chains back as they were.
- While Bedrock is on, the Models and Agents tabs refuse an NVIDIA model in a chain.
- To give a tier other Claude models, set its chain to Bedrock ids on the Models tab, or
  `PUT tiers/judge { "chain": ["bedrock:anthropic.claude-opus-5-5", "bedrock:anthropic.claude-sonnet-5-5"] }`.
  An empty chain goes back to the default.

### What Claude is sent

- **Thinking.** Adaptive, summarized so the console can show it, steered by the tier's effort. Haiku 4.5 gets neither
  thinking nor effort. Fable 5.1 and Opus 5.5 cannot turn thinking off; the desk never asks them to.
- **No temperature.** The current models refuse sampling settings, so the 0.2 the AI Trader asks for is not sent.
- **Tools.** `tool_choice: auto`, or `none` once the tools close. A forced choice is refused by these models.
- **Prompt cache.** Explicit breakpoints on the agent's own system prompt and on the tool definitions, so an agent's
  repeated calls read them from the cache. The memories and the time after the prompt are not cached.
- **Tool loops are append-only.** An assistant turn goes back to the model that wrote it exactly as it came, its
  thinking blocks and their signatures unchanged. Thinking blocks are bound to their model, so another model, after a
  fallback, gets the turn's words and tool calls only.
- **The answer.** The finish reason is put in the desk's words: `end_turn` is `stop`, `max_tokens` is `length`,
  `tool_use` is `tool_calls`. The usage counts the cache reads and writes. The answer's cost at list price is
  `costUsd` on the stream's `done` event and on `POST ask`; it is null when NVIDIA answered.

### When Bedrock says no

| Bedrock says | The attempt | Then |
| --- | --- | --- |
| 429, throttling | `http 429: throttled by Bedrock` | Capacity: asked once more after `Ai:CapacityRetrySeconds`, then the next model |
| 503, model not ready, service unavailable, 529 overloaded | `http 503: …` | Capacity, as above |
| 403 or 404, or 401 "not available" | `http 403: Bedrock model access is not enabled for anthropic.claude-… in us-east-1` | The next model |
| 401 or 403 "not authorized to perform" (IAM) | `the server's AWS role is not allowed to call Bedrock (an IAM permission is missing)` | The next model |
| 401, or 403 for the signature | `Bedrock refused the server's AWS credentials` | The next model |
| A `refusal` stop | `refused: the model's safeguards declined (category: …)` | The next model. Bedrock has no server-side fallback, so this is it. A refusal does not cool the model. |

An AWS account number in the provider's words is masked. Neither credentials nor request bodies are logged. The open
models' refusals read the same way (`BedrockRefusals`, shared by both clients).

### Nothing calls Bedrock by itself

Every Bedrock call is billed, so:

- **The health probe never asks a model on Bedrock**, Claude or open. A cooled one waits out its cooling and is back in
  its place with its next real answer.
- **No test or CI job reaches AWS.** The tests stream from a scripted endpoint through Anthropic's own SDK client with
  signing switched off, and a scripted Titan (`AiBedrockTests`); the open models from a scripted OpenAI-compatible
  endpoint with a stand-in signer, and the real signer only with made-up credentials and nothing sent
  (`AiBedrockOpenTests`). The test settings switch the open models off unless a test is about them.
- **Off is off.** With `Enabled` false the SDK clients are never even made. The open models' signer looks for
  credentials only when a chain reaches one of them, never at start.

### Open models on Bedrock

The third provider (owner, 10 Oct 2026): in the three days to 10 Oct, 12% of calls failed on every NVIDIA model of
their chain, and answers took 37 s on average. These answered from the server in about 1 to 2 s on 10 Oct, through the
OpenAI-compatible endpoint in `us-east-1`. From 11 Oct each chat tier is four of them, from four makers, and NVIDIA is
not asked (owner: "leave NVIDIA, put everything on Bedrock"):

| Tier | Chain while Claude is off |
| --- | --- |
| Judge | `bedrock-oss:moonshotai.kimi-k2.5` → `bedrock-oss:zai.glm-5` → `bedrock-oss:deepseek.v3.2` → `bedrock-oss:qwen.qwen3-235b-a22b-2507` |
| Analyst | `bedrock-oss:deepseek.v3.2` → `bedrock-oss:moonshotai.kimi-k2.5` → `bedrock-oss:qwen.qwen3-235b-a22b-2507` → `bedrock-oss:zai.glm-5` |
| Extract | `bedrock-oss:openai.gpt-oss-120b` → `bedrock-oss:mistral.mistral-large-3-675b-instruct` → `bedrock-oss:deepseek.v3.2` → `bedrock-oss:nvidia.nemotron-super-3-120b` |

- The models a chain may name (`AiCatalog.BedrockOpenModels`): those six, `nvidia.nemotron-super-3-120b` and
  `minimax.minimax-m2.5`. Claude, OpenAI's GPT-5 and later models and Grok did not answer there for this account.
- `Ai:BedrockOpen:Enabled` (default `true`; `.env` `AI_BEDROCK_OPEN_ENABLED=false` turns it off): off, a `bedrock-oss:`
  model is skipped with its reason and the chains are NVIDIA's again. The region is `Ai:Bedrock:Region`.
- With Claude on, nothing changes: every chain is Claude, and the Models and Agents tabs refuse an open model too.
- An owner's chain may name `bedrock-oss:` models; it is walked as set.
- **Signing.** Each request's exact body is signed with SigV4 (service `bedrock-mantle`, the region above) by
  AWSSDK.Core's `AWSSigV4Signer`, with the default AWS credential chain: on the server, the EC2 instance profile. The
  credentials are asked for on every request, so a rotated role key is used at once. A machine with none fails the
  attempt as `unreachable (AWS: could not sign the request: …)` and the chain moves on.
- **Prices** (`Ai:BedrockOpen:Prices`): AWS's Standard on-demand prices in US East (N. Virginia), as its Bedrock
  pricing page gave them on 10 Oct, in US dollars per million tokens: Kimi K2.5 0.60 / 3.00, GLM-5 1.00 / 3.20,
  DeepSeek V3.2 0.62 / 1.85, gpt-oss-120b 0.15 / 0.60, Mistral Large 3 0.50 / 1.50, Nemotron 3 Super 0.15 / 0.65,
  MiniMax M2.5 0.30 / 1.20. The page gave no N. Virginia price for Qwen3 235B A22B 2507, so its cost is unknown, not
  guessed.

### Embeddings

Search and memory compare vectors, and two models' vectors cannot be compared, so one embedding model is active at a
time (`AiEmbedder`):

- It is NVIDIA's Nemotron Embed until the re-embedding has run.
- **The desk's own model** (`local:BAAI/bge-small-en-v1.5`, MIT) runs on the server's CPU: no key, no bill, and no text
  leaves the server. It came on 1 Jan 2027, after NVIDIA's hosted embedding models had answered nothing since 12 Dec.
- **The re-embedding** (`POST embeddings/reembed`, admin) embeds every memory and every doc passage with the desk's own
  model where its files are installed, else with Titan Text Embeddings V2 on Bedrock (`bedrock-runtime` InvokeModel,
  one text a call, four at a time) while Bedrock is on. It saves the vectors, their model and the switch
  (`system_settings` row `ai.embedding.model`) in one transaction, and only once all of them are made. A failure
  part-way changes nothing.
- It runs in the background and answers 202. It is one row on the Calls tab (agent `reembed`).
- Readers use only the active model's vectors. A passage or memory with another model's vector is embedded again when
  next needed: the doc indexer on its next run, a memory when it is next ranked.
- `GET embeddings` shows the active model, the target, and how many vectors each model holds.
- A provider switched off gives the work back to NVIDIA's model. The desk's own model stays the active one even when its
  files are missing: the page says so, and search goes by words until they are back.

**The helper.** `tools/embed_texts.py` holds the model: one JSON request a line in, one JSON answer a line out. The API
starts it on the first text (`LocalEmbeddingProcess`; loading takes seconds), asks it one request at a time and puts it
away after 15 minutes without one, which frees its memory (up to about 800 MB). It uses two threads at a low priority,
so the desk's own work comes first. All 2,185 texts of 1 Jan 2027 took it five minutes on the server. One that dies or does not answer in time (20 s for a question, 180 s for a batch) is replaced at the next
request. It never touches the network: the weights (133 MB, a pinned revision, checksum checked) are fetched once with
`python tools/embed_texts.py --download` into `data/models/huggingface/`, which a deploy leaves alone.

| Setting (`Ai:LocalEmbedding`) | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Off: the helper is never started, and the re-embedding's target is Titan |
| `MemoryMinScore` | 0.55 | As `Ai:MemoryMinScore`, for this model: its similarities sit higher and closer together than Nemotron's |

### Not on Bedrock

Bedrock does not offer, so the desk does not use there: structured outputs; server-side tools (web search and fetch,
code execution); Message Batches; the Models API; server-side `fallbacks`; top-level automatic `cache_control` (the desk
sets explicit breakpoints). Tool use, thinking, prompt caching with explicit breakpoints and streaming work.

### What the owner does in AWS

1. **Model access.** In the Bedrock console, in `us-east-1`, enable access to Claude Fable 5.1, Opus 5.5, Sonnet 5.5
   and Haiku 5.5, and to Titan Text Embeddings V2.
2. **The instance role.** The role of the EC2 instance profile allows `bedrock-mantle:CreateInference` (Claude through
   the Messages API) and `bedrock:InvokeModel` on Titan Text Embeddings V2, and nothing else. No access key is made.
   The open models answered with the role as it was on 10 Oct: nothing more to enable for them. Voice needs two more:
   `polly:SynthesizeSpeech` for spoken replies and `transcribe:StartStreamTranscriptionWebSocket` for writing voice
   notes down ([Voice](#voice-ira)).
3. **A budget alarm.** An AWS Budgets monthly cost budget with an e-mail alert, so a runaway loop is seen the same day.
4. Then `AI_BEDROCK_ENABLED=true` in the server's `.env` and a deploy. Test each Claude model once from the Models tab,
   then run the re-embedding.

### Claude Code

Since 7 Dec 2026 (owner's decision), Claude through the owner's own Claude Code sign-in on the server is the
fourth provider. On the desk's date it is the only one that answers: the open models stopped on 3 Dec.

- **On:** `AI_CLAUDE_CODE_ENABLED=true` in `.env` (written as `Ai:ClaudeCode:Enabled`). Every untouched chat tier is then
  Claude Code first (`AiTierDef.ClaudeCodeChain`): Judge Opus 5.6 → Opus 5.5 → Sonnet 5.5, Analyst Sonnet 5.5 →
  Haiku 5.5, Extract Haiku 5.5 → Sonnet 5.5. (Judge began with Opus 5.5 until 1 Jan 2027.) The model follows each
  tier's volume, because every call counts against the same subscription as the owner's own Claude Code. A chain the
  owner sets on the AI page wins, as for every provider.
- **The CLI:** installed for the `ubuntu` user with Anthropic's installer (`~/.local/bin/claude`), or
  `Ai:ClaudeCode:Command`.
- **The token:** the one from `claude setup-token`, in `~/.config/openfno/claude-code.token` (folder 700, file 600),
  else `CLAUDE_CODE_OAUTH_TOKEN`. It is never in `.env`, the settings or git. The API reads it per call and gives it
  to the CLI alone, so the strategy runners and scripts never have it in their environment. No outcome or log line
  carries it; an error that repeats it is masked.
- **What a run can do: answer, nothing else.**
  - Flags: `--tools ""` (no built-in tool: no shell, no file read or write, no web fetch), `--strict-mcp-config` (no
    MCP server), `--setting-sources ""` (no settings files, so no hooks), `--disable-slash-commands`,
    `--no-session-persistence`.
  - It runs in a new empty folder that is removed afterwards.
  - Its environment is built from nothing: `PATH`, locale and time zone, its own `HOME`
    (`~/.local/share/openfno/claude-code`), the token, and the switches that turn off update checks, telemetry and
    error reports. No database password or other secret of the desk's is passed.
  - A prompt injected through a headline or a tool result can at most change the words. The only tools are the
    desk's own read-only ones, which the gateway runs as for any model.
- **Tools without the CLI's tools:** the agent's prompt goes in a file (`--system-prompt-file`) with a short
  "How you answer" section. The conversation, the tool list and each tool's result go on stdin as text. The answer is
  one JSON object (`--json-schema`): `text` and `tool_calls`, read back as an ordinary answer or tool round. This is
  how Ira's mind runs (Ira's `models/claude_code.py`).
- **Limits:**
  - At most `Ai:ClaudeCode:MaxConcurrent` (2) CLI processes at once; a call waits for a free one within
    `TimeoutSeconds` (240).
  - The answer is not streamed: it arrives whole.
  - A call's row names the model the CLI says answered (`modelUsage`), also when that is not the one asked.
  - A usage or rate limit is capacity (429): asked once more, then the next model in the chain.
  - A sign-in that stopped working says so (401).
  - The health probe never asks these models.
  - Cost shows as unknown: there is no per-token bill.

## A call

`AiGateway` is the one door every call goes through. In order:

1. **The agent's switch.** A planned agent, or one switched off, is refused (409).
2. **The providers.** A model whose provider cannot be asked (no NVIDIA key; Bedrock off) is skipped. With nothing
   left in the chain the call is refused (503), with the reason: where the key goes, or that Bedrock is off.
3. **The desk's own rate limit** (`AiRateLimiter`, in memory). A call is refused (429, with `Retry-After`) when it would
   exceed any of these:
   - 30 questions per user in ten minutes;
   - 30 calls per minute for the whole desk, below the free tier's unpublished limit of about 40;
   - 4 calls in flight at once, and 2 per user.
4. **The audit row.** It is written as `running` before the first model is asked, so a slow call shows on the Calls tab.
5. **The chain.** Each model is asked in turn, streamed. Every model tried becomes an attempt with its outcome, seconds
   and HTTP status.
6. **The row is completed**, however the call ended:
   - `ok`: the answer, the reasoning, the tokens and the finish reason;
   - `failed`: every model's reason;
   - `cancelled`: the asker stopped it; what had arrived is kept.

A refused call is a row too, with no attempts, so "why did nothing happen" has an answer on the page. A row still
`running` 20 minutes after it started (the API restarted under it) reads as `failed`.

Timeouts per model (`Ai` settings):

| Limit | Default | Meaning |
| --- | --- | --- |
| First token | 90 s | Headers and the first reasoning or answer token |
| Silence | 60 s | A gap between tokens, mid-answer |
| Ceiling | 300 s | The whole attempt |

The stream is not only a nicety. Behind Cloudflare, a response that sends nothing for 100 seconds is cut, and a
reasoning model can think for longer than that.

## Desk tools (Phase 2)

The Desk Assistant answers from the desk's own records. The model asks for tools itself, in rounds:

1. The model either answers or asks for tools.
2. The gateway runs the tools on the server and asks the model again with what they found.
3. This repeats until the model answers.

Every tool only reads (`IAiTool`); none places, cancels or switches anything. Each tool is built from the service the
matching console page uses, so the numbers are the page's numbers. The one exception is the Desk Assistant's five
proposal tools, offered only in an admin's chat: each stores a pending action and nothing else
([Actions (with a PIN)](#actions-with-a-pin)).

| Tool | Reads | Built on |
| --- | --- | --- |
| `get_runs` | A day's runs with net P&L (realized − charges + open legs while active, as the Desk shows) | `LiveRunHistoryBuilder` |
| `get_strategy_history` | A strategy's, underlying's or account's period (this or last month, 7 or 30 days, from/to) in one call: totals, net by day, best and worst runs, closed-trade stats | `LiveRunHistoryBuilder` (paged), `paper_positions` |
| `get_run` | One run: settings, P&L, then a summary or one section (legs, orders, signals) in a time window | `PositionViewBuilder`, `RunPnl`, the run's rows |
| `get_open_positions` | Every open leg, marked, with its mark's age | `OpenPositionsBuilder` |
| `get_quotes` | Indices, large caps and commodities with the day's change; India VIX | `IMarketPulseService`, the NIFTY chain header |
| `get_option_chain_summary` | PCR, max pain, walls, ATM IV, OI totals for an underlying | `OptionChainService` (the header) |
| `get_incidents` | Sentinel's live or recent incidents | `incidents` |
| `get_latest_checkup` | The newest finished checkup, every item with what to do | `CheckupsController.ToDetail` |
| `get_forecasts` | A session's forecasts and scores | `ForecastsController.ToView` |
| `get_news` | Headlines and a stock's filings, with FinBERT sentiment | `MarketIntelligenceQueries` |
| `get_strategy_spec` | A strategy's written spec, or the list of strategies | `StrategyCatalogService`, `docs/strategies` |
| `search_docs` | The passages of the desk's docs closest to a question, with file and section | `AiDocIndex` (below) |

`get_run` starts with a summary on purpose. On 30 Sep one busy run had 344 legs, 688 orders and 9,636 signals. The
summary gives:

- counts;
- realized P&L by IST hour;
- the five best and worst legs;
- the open legs;
- the last signals.

A small run gets its full lists as well. For the rest, the model asks for a section and an `HH:mm` window.

Legs, orders and signals carry their times to the second, and rows in the same second come in the order they were
written. Each signal also carries `facts`: the top-level values of its metadata, such as spot, ATM strike, EMAs and OI
change, at most 16. Both came from the reviewer's false "deviated" verdicts of 1 Oct:
- To the minute, a Fulcrum roll's close and the next open looked simultaneous, and it saw two groups held at once.
- Without the spot and the strike, it called an ATM put 500 points out of the money.

### Limits

Each limit is an `Ai` setting.

| Limit | Default |
| --- | --- |
| Rounds in which tools are open | 4 |
| Tool calls per question | 8 |
| Characters of one tool's answer | 16,000 (past it the model is told to narrow down) |
| Time per tool | 30 s |

After the last tool round the tools close (`tool_choice: none`). If a model still asks for one, the question moves on
to the next model. The same call made twice in one question is read once. A model whose failure in an earlier round
cost a long wait is not asked again in the same question.

Every way a tool call can go wrong is answered to the model in words, so it can correct itself. This covers:

- an unknown tool;
- arguments that are not valid JSON, or out of range;
- a tool that is slow or throws. The model sees the exception's type only, never its message.

### What leaves the server

A tool's answer is sent to the provider, so it is projected field by field, never an entity. Free text (stop reasons,
incident evidence, checkup items) goes through `IncidentRedaction.Mask` and then `AiToolFormat.Hosts`. Between them
they remove:

- tokens and passwords;
- the machine's name, EC2 host names and IPv4 addresses;
- home paths.

Emails, broker ids and user ids are never selected. Account user names are kept: the questions are about accounts.
`AiToolDataTests` seeds the desk with each of these secrets and reads every tool's answer as the model would.

### The audit row

Each call also stores:

- `ToolsJson`: every call with its round, arguments, outcome, rows, as-of time, seconds, and the exact text the model
  was given;
- `Rounds` and `ToolCalls`;
- the round of each attempt.

The stored reasoning keeps each round's working, labelled `[round n]`.

## The event stream

`POST /api/Ai/ask/stream` answers `text/event-stream`:

| Event | Data |
| --- | --- |
| `start` | `{ callId, chain }` |
| `attempt` | `{ model, n, of, round }`: `n`/`of` count the models still available in that round |
| `reasoning` | `{ text }`: a piece of the model's reasoning (Nemotron streams it first) |
| `delta` | `{ text }`: a piece of the answer |
| `fallback` | `{ model, reason, next }`: discard what streamed since the last `attempt` |
| `tool` | `{ round, id, name, arguments, ok, error, seconds, rows, asOfUtc, summary, resultChars, result }`: a tool ran; what streamed in this round was working, not the answer |
| `done` | `{ callId, model, seconds, finishReason, usage, fallbacks, toolCalls, rounds }` |
| `error` | `{ callId, error }`: every model failed |

A `: ping` comment goes out every 15 s. Closing the request cancels the call.

A refusal comes back before any event as plain JSON `{ error, callId, retryAfterSeconds }`:

- 400: bad input;
- 409: agent off;
- 429: limit;
- 503: no key.

`POST /api/Ai/ask` is the same call without streaming, for scripts. Behind Cloudflare it is cut at 100 s.

## Endpoints

All under `api/Ai`, admin only.

| Endpoint | What |
| --- | --- |
| `GET overview` | Provider and key status, tiers, today's numbers (IST day), per-model use, last success and error, agent counts |
| `GET agents` | Every agent (built or planned) with its chain, switch, last call and today's use; whether the owner can talk with it (`chat`) and what it reads then (`chatTools`); the desk's rule-based parts |
| `PUT agents/{key}` | `{ enabled, chain, resetChain, reason }`: 409 for a planned agent |
| `PUT tiers/{tier}` | `{ chain, reason }`: an empty chain goes back to the default |
| `GET models?refresh=` | NVIDIA's catalog (cached 10 min) and the Claude models on Bedrock, in-use models first; each one's provider, whether it can be asked now, its list price (Bedrock), last test and today's attempts; local models (FinBERT, the desk's own embedding model) |
| `POST models/test` | `{ model }`: one tiny question to one model, logged as agent `model-test` |
| `GET embeddings` | The embedding model in use, whether it answers and when it last did, the re-embedding's target, and the vectors each model holds |
| `POST embeddings/reembed` | Embeds every memory and doc passage with the desk's own model (or Titan), then switches to it; 202, or 409 when there is no model to switch to ([Embeddings](#embeddings)) |
| `GET calls?agent=&outcome=&model=&take=&beforeId=` | The log, newest first, paged by id |
| `GET calls/{id}` | One call in full: system prompt, messages, attempts, reasoning, answer, usage, the request's parameters |
| `POST ask/stream`, `POST ask` | Ask: `{ messages, tier, system, maxTokens, temperature, conversationId, agent }` |
| `GET voice` | `{ name, enabled, speakReplies, handsFreePerMinute }`: the assistant's name as it is now, the switches and the hands-free budget ([Hands-free](#hands-free)) |
| `POST voice/transcribe?conversationId=&wake=` | A spoken question written down: the body is the recording as `audio/wav`; returns `{ text, callId, seconds }`, and with `wake=1` also `{ addressed, question }` ([Voice](#voice-ira)) |
| `POST voice/speak` | `{ text, callId? }`: the answer's spoken version as `audio/mpeg` ([Voice](#voice-ira)) |
| `GET actions/pin` | `{ enabled, set, lockedUntilUtc, confirmSeconds }` for the signed-in admin; never the PIN ([Actions](#actions-with-a-pin)) |
| `PUT actions/pin` | `{ pin }`: sets or resets the signed-in admin's PIN (4 to 8 digits); 400 for another shape |
| `POST actions/{id}/confirm` | `{ pin }`: carries out a console action once; 200 with how it ended, 403 wrong PIN, 423 locked, 409 no longer waiting, 404 not this admin's |
| `POST actions/{id}/cancel` | Cancels a console action while it waits; 409 once it no longer does |

Since memory (1 Oct):
- A row of `GET calls` also carries `feedback` (1, -1 or null) and `memoryCount`.
- `GET calls/{id}` carries `memoryIds` and `feedback`.
- The stream's `done` event and `POST ask` carry `memoryIds`.

The memory endpoints are under [Memory](#memory). The phone's (`api/Ira`) are under
[Ira on the phone](#ira-on-the-phone).

## Scheduled agents (Phase 3)

The three Phase 3 agents **start switched off**: they call the provider by themselves, so the owner turns each one
on from AI → Agents. The Desk Assistant starts on, and so do the Phase 4 agents (owner, 10 Oct: every AI agent built
and on): the four desk analysts, the three checks around the AI Trader, and the three below, each of which reads only
what code measured, works outside the session, and makes a handful of calls a day or a week.

`AiAgentScheduler`, a hosted service, runs once a minute:
- It waits 90 s after a start before its first round.
- Each switched-on agent does one piece of its due work: one run, one batch, one incident.
- One agent failing is logged and the next still runs.
- A failed tick is caught, so the scheduler can never stop the API.
- Nothing runs without a key, or with `Ai:SchedulerEnabled` false (set it false on a second API, such as a local one).

Every output is a row of `ai_reports`, one per agent and subject, so an agent that runs again finds its work done:

| Status | Meaning |
| --- | --- |
| `ok` | Written, and its check passed |
| `invalid` | The model answered, but the answer failed its check. The text is kept. |
| `failed` | No model answered, or (a run review) it stopped on the desk's side: a tool or the database threw. Tried again after 15 minutes, at most `Ai:MaxReportAttempts` times (3). |

A good report is never overwritten by a later failure. Each report links to its model call.

A run review turned away for capacity is `failed` and waits the same 15 minutes, but it is **not counted** as one of
the run's tries: no model read the run. That covers a refusal by the desk's own rate limit (429), and a call in which
every model that failed refused for capacity (`AiGateway.IsCapacityRefusal`: HTTP 429, 502 or 503, or "overloaded",
"temporarily" or "capacity" in the reason). A failure of any other kind (a timeout, a 500, an answer not in the asked
shape) still counts. Until 1 Oct a busy hour could spend all three tries and leave the run unreviewed. The report's
error starts "Turned away for capacity, not counted as a try".

| Agent | Due | Input | Output |
| --- | --- | --- | --- |
| Trade Reviewer (judge) | A stopped run from the last two days, 10 minutes after it stopped and after `Ai:ReviewAfterIst` (15:45) on its day. So NSE runs after 15:45, MCX runs after MCX closes (23:30, or 23:55 from November to March). Manual books and alert runs are skipped. The market it is handed for the run's day is that exchange's session in the calendar, MCX's winter close and special sessions included. | The run's `get_run` summary and its spec, handed over up front. It can read more with `get_run`, `get_strategy_spec`, `get_quotes` and `get_option_chain_summary`. | Verdict (followed / deviated / unclear), what was kept and what was not, stale-quote fills, market context, one thing worth testing, a journal |
| News Analyst (extract) | Every `Ai:NewsEveryMinutes` (10). A batch of `Ai:NewsBatchSize` (8) items it has not read, filings first, from the last `Ai:NewsLookbackHours` (24) by publication time; never the 2020 backfills. | The items' text | One record per item: event, direction, symbols, numbers with quotes, confidence |
| Incident Explainer (judge) | A live incident of medium or worse, first seen in the last day | The incident, its evidence masked. It can read with `get_incidents`, `get_latest_checkup`, `get_runs`, `get_open_positions` and `get_quotes`. | What happened, likely why, what to do, urgency |

A **deviated** verdict is asked a second time, separately, before it is stored. It stands only when the second
review also finds a deviation. Otherwise the report is **unclear**, says that the two reviews disagreed, and keeps the
first review's text. On 1 Oct the same model, given the same data, called run 308 followed and its twin, run 309,
deviated; a false deviation is the review that teaches the wrong lesson. Followed and unclear verdicts are asked once.

Each output is checked before it is stored as `ok`:
- **Reviews and explanations** must be the JSON asked for. `AiJson` accepts a fenced block or a sentence around it.
- **News records** must use the listed events and directions and a confidence from 0 to 1. Every number's quote must
  appear in the item's own text; case, spacing and typographic quotes are ignored. A number the model made up
  cannot pass. The share of `ok` among `ok` + `invalid` is the "JSON validity" the roadmap asks to keep above 98%;
  `GET reports/stats` gives it per day.
- **A news answer that is not one whole object** still counts record by record (`AiJson.ObjectsUnder`). One record
  the model broke is `invalid` on its own, and the rest of the batch is kept. Items after the point where an answer
  was cut off at the token limit are `failed`, so a later batch reads them again. Before 1 Oct this lost the whole
  batch: 48 of 203 items that day.

**The daily digest.** The AI sends one Telegram message a day to the system channel (`AiDailyDigest`,
`Ai:ReviewDigestToTelegram`), never one per review or per decision. It carries:
- the AI Trader's day, when it was on or looked that day (see [AI Trader](ai_trader.md#daily-digest));
- the run reviews written since the last digest: how many kept to their spec, and the ones that did not;
- one short section for each desk analyst that ran
  ([below](#where-their-reports-go)).
- a line each for the Phase 4 agents that wrote since the last digest, and only for those: the Data Curator's
  passes with their high findings, the circulars read with the ones that apply, the week's research note with its
  ideas. On a day with no NSE session such a line is reason enough to send one, so the Saturday triage and the
  Sunday note reach Telegram the same afternoon.

When it goes:
- After the NSE close and `Ai:ReviewAfterIst` (15:45), whichever is later, by which time the AI Trader's shadow book
  has been squared off.
- While the Trade Reviewer is on, it also waits for the reviews still owed, a failed one with tries left included, for
  at most two hours; past that it says how many are still owed. A review written after the digest, such as an MCX
  run's after the MCX close, goes in the next day's.
- On a day with no NSE session (the exchange calendar, not the weekday), only if the AI Trader looked that day or a
  Phase 4 agent wrote since the last digest; then after 15:45.
- A section with nothing to say is left out; with nothing at all, nothing is sent.

It is a scheduled job, not an agent: it asks no model and runs whichever agents are on. Before it goes, the time it
was sent (`ai.reviewer.lastDigestUtc`) and the day it was for (`ai.digest.lastDay`) are kept in `system_settings`, so
neither a restart nor the next minute sends a second one for that day. A day found with nothing to say once due is
kept too (`ai.digest.lastEmptyDay`); a look later that evening still goes that day.

**A missed day is sent late.** Until 1 Oct, if the API was down from the close until midnight, that day's digest was
never sent, and the next one covered only its own day. Now, on the next minute the scheduler runs (90 seconds after a
start):
- It looks back up to seven days for days that should have had a digest (an NSE trading day, or a day the AI Trader
  looked), after the last one sent or found empty.
- The latest of them is sent then, titled with its day and **"(sent late)"**, for example "AI day, Wed 30 Sep (sent
  late)". It carries that day's AI Trader section and the reviews written since the last digest. It does not wait for
  reviews still owed; it says how many.
- Older missed days are not sent: they are one line in it, "The digests for Mon 28 Sep–Tue 29 Sep were missed."
- It is kept like any digest, so it never goes twice. The day it is sent on still gets its own digest after its close.
  If the API comes back after that close, the late one goes first and that day's own the next minute.
- With nothing to say (no AI Trader look or position that day, no review written, no older day missed) nothing is
  sent, and the day is kept as empty. Reviews still owed are not on their own a reason to send one late: an MCX run
  stopped at the close is still owed after midnight.
- With no digest ever sent or found empty, there is nothing to catch up from, and nothing goes.

Endpoints, admin only:

| Endpoint | What |
| --- | --- |
| `GET reports?agent=&subjectType=&status=&date=&take=&beforeId=` | Reports, newest first |
| `GET reports/{id}` | One report: body and data |
| `GET reports/stats?days=` | Per agent and day: ok, invalid, failed, and the valid share |
| `POST agents/{key}/run` | `{ subjectId }` (a run or incident id, a replay's id for `ai-trader-reflect`, a filing's id for `fundamental-analyst`, an AI Trader order's id for `execution-reporter`, or none for the next due work; the technical, options and macro analysts take none and write about the minute they run). Runs in the background and answers 202; the report appears when the model has answered. |

## The desk analysts (Phase 4)

Four advisory agents built on 10 Oct (owner: every AI agent built and on). Each reads facts the **code** computed from
the desk's own records, answers one JSON object, and code checks the answer before it counts. None places, changes or
cancels anything, and nothing trades on them; the AI Trader's brief reads three of them.

- **On by default.** Unlike the Phase 3 agents, they start switched on. The switch on AI → Agents still turns each off.
- **Model.** The Analyst tier (Kimi K3 → Nemotron 3 Super → GLM-5.3). Temperature 0.2, at most 4,000 answer tokens; the
  Fundamental Analyst 0 and 6,000.
- **Trading days** are the NSE calendar's (`IMarketSessionService`), not the weekday: a holiday or a weekend has no
  slot.
- **Memory.** All four are in `Ai:MemoryAgents`, so a 👎 with a correction, or a `/remember` note, in their chat
  becomes their memory and is read in their scheduled work too.

### Slots

The Technical, Options/OI and Macro Analysts write at fixed IST times (`AnalystSchedule`, `SlotAnalystAgent`). Each
time is a **slot**: one report (subject type `check`, subject id the day and time, `2026-10-12 08:20`), written once.

- A slot is written while its **window** lasts (the table below). One missed through its whole window, the API down
  say, is not written late: its facts would be of another moment.
- A failed try (no model answered, or the facts could not be built) is tried again after 15 minutes while the window
  lasts, at most `Ai:MaxReportAttempts` (3) times. A refusal for capacity waits the same 15 minutes and is not counted.
- With nothing to read at all (no bars, no chain, no factor recorded), no model is asked: the slot is a failed try.
- An answer that is not the JSON asked for, or fails its check, is `invalid`, with the reason and the model's text.
- **Run now** on AI → Agents writes a report for the current minute, whatever the schedule says.
- The facts handed over are stored with the report (`facts` in its data), so a report shows what every number was
  checked against.

**The numbers check** (`FactNumbers`). Every number the answer states (in a reason, a line, a summary) must be one
the code handed over:
- the same value, or that value rounded to one place fewer (PCR 0.92 may be written 0.9, not 1);
- a price of 100 or more may be rounded or cut to fewer places, down to a whole number (25,310.5 as 25,310 or 25,311,
  never 25,312);
- never with more places than were given, and the sign is not read ("fell 0.13%");
- what is not a stated number is taken out first: times (09:30), dates (7 Oct), indicator periods (EMA 20, ATR(14),
  5-minute), index names with digits (NIFTY 50, S&P 500), ATM+1, ordinals, and a number written straight after
  letters (EMA20, Q2, FY27, m3).

| Analyst | Slots (IST) | Each written within |
|---|---|---|
| Technical | 08:20; and 09:30, 10:00 … 15:00 while an index option is open | 08:20 until the 09:15 open; each half hour within its half hour, inside the session |
| Options/OI | 08:30, 10:30, 13:00, 14:30 | 08:30 until 09:15; 10:30 until 13:00; 13:00 until 14:30; 14:30 until 15:30 |
| Macro | 08:45 | until the 09:15 open |

### Technical Analyst

- **Reads** (`TechnicalAnalystAgent`): for NIFTY, BANKNIFTY and SENSEX, the recorded 1-minute bars up to the moment
  (`ILiveDataService.GetBarsUntilAsync`, 2,500 minutes), the regular session only (`SituationMath.Session`). From
  them, in code: the last price and its bar, the previous close and the change, the session's open, high, low and
  range, the previous session's high, low and close, EMA 20 and EMA 50 and ATR(14) on 5-minute bars (the brief's own
  arithmetic), the last half hour in the session. VWAP is not available: an index trades no volume. **Levels**: the
  session's and the previous session's highs and lows, the previous close (before the open: the last close), the two
  EMAs, and up to three swing highs above the price and three swing lows below it, found on 15-minute bars
  (`MarketStructure`, fractal, two bars each side). One level per price, highest first, each with its distance from
  the price. Before the open the facts are the last session's and say so. An index with no bars is marked not
  available and is not graded.
- **When**: 08:20 IST on trading days; and on the half hour from 09:30 to 15:00, inside the session's hours (the
  calendar's, a half day included), only while an open NIFTY, BANKNIFTY or SENSEX option is held: in the AI Trader's
  shadow book that day, or as an open leg of a live strategy run (running or stopping; recaps left out), its own
  account's included.
- **Writes**: for each index, a bias (bullish, bearish, neutral), a grade A to D (A a clean trend with room, D
  conflicting or broken: how readable the setup is, not a forecast), 1 to 4 key levels and a one-line reason; a
  summary. Title: `Technical 08:20: NIFTY bullish B · BANKNIFTY neutral C · SENSEX bullish B`.
- **Checked**: every index with facts graded once, none without; a listed bias and grade; each key level one of that
  index's levels (by the numbers rule); no number in a reason or the summary that the facts do not hold.

### Options/OI Analyst

- **Reads** (`OptionsAnalystAgent`): each index's nearest-expiry chain as recorded, as of the slot
  (`OptionChainService.GetViewAsync` on the captures only, and `GetTrendAsync` for the session): the capture's time
  (at 08:30 the last session's, and the facts say so), expiry and days to it, the spot and ATM strike, PCR and the
  PCR of the day's OI change, max pain and the spot's distance from it, the two heaviest call strikes and the two
  heaviest put strikes with their OI in lakh and their distance from the spot, total OI each side and its change on
  the day, ATM IV; and against the session's first capture, the PCR then and its change, the call and put OI change,
  ATM IV then and its change. All computed in code, so the model never has to.
- **When**: 08:30, 10:30, 13:00 and 14:30 IST on trading days.
- **Writes**: for each index with a chain, a stance (bullish, bearish, neutral, range-bound) and 1 to 4 short lines:
  where the walls sit against the spot, what OI and PCR show, what IV says about option prices; a summary.
- **Checked**: each index with a chain read once, none without; a listed stance; every number in an index's lines one
  of **that index's** facts; the summary's numbers any index's.

### Macro Analyst

- **Reads** (`MacroAnalystAgent`): the Market factors page's data as of the slot, each fact a line written by code
  with an id (`m1`, `m2` …): NIFTY's last close and its move; GIFT Nifty's latest morning snapshot (NSE IX), its move
  and its distance from NIFTY's last close (a future: part of that is its premium); this morning's snapshots of the
  S&P 500 futures, the Nikkei, the Hang Seng and the KOSPI; the last closes of the S&P 500, Nasdaq 100, Dow, CBOE VIX,
  Nikkei, Hang Seng, KOSPI, Euro Stoxx 50, FTSE 100, Brent, gold, the dollar index, the US 10-year yield and USD/INR
  (only bars dated before today, which have all closed by 08:45); the latest FII/FPI and DII cash flows and FII's last
  five recorded sessions; India VIX's last close and its move; today's events, holidays and expiries
  (`MarketFactorsQueries.EventsAsync`). A snapshot taken after the slot is not known at it.
- **When**: 08:45 IST on trading days.
- **Writes**: a bias band (bearish, lean bearish, neutral, lean bullish, bullish), a position-size modifier, the facts
  it rests on by id, a reason and what would change the view. Title: `Macro 08:45: lean bullish, size ×0.80`.
- **Checked**: a listed band; a size modifier, which code **clamps to 0.5–1.0** whatever the model asked (the report
  keeps both and says it was clamped); one or more facts cited, each an id that was handed over; no number in the
  reason or the risks that the facts do not state (its own size modifier may be said in words).

### Market Impact Analyst

Added 16 Nov 2026. The owner wanted to know at once when news comes, how much it can move the market, and what the
world's markets mean for India's.

- **Reads** (`MarketImpactAgent`): the headlines the desk first saw in the last `Ai:MarketImpactLookbackMinutes`
  (120) that it has not read yet, newest first, `Ai:MarketImpactBatchSize` (10) to a call. Up to
  `Ai:MarketImpactBatchesPerTurn` (3) calls a turn while full batches keep coming. A headline published over a day ago
  is history, whatever the recorder saw. It also reads the stories it rated 2 or more in the last six hours (up to 12),
  so it can name one an item repeats.
- **When**: every `Ai:MarketImpactEveryMinutes` (2), around the clock. On from the start; the switch on AI → Agents
  turns it off. Analyst tier.
- **Writes**: one report per headline (subject type `news`).
  - **Impact 0 to 3:**
    - 3: NIFTY by about 1% or more, or a changed day.
    - 2: NIFTY by 0.3% to 1%, a heavyweight or a sector.
    - 1: small.
    - 0: none.
  - **For a 2 or a 3, also:**
    - the scope (global, india, sector, company);
    - the channels (oil, rates-dollar, rupee, fii-flows, global-risk, india-policy, geopolitics, sector, company, other);
    - which way NIFTY is pushed (up, down, mixed, unclear);
    - the day's swing (higher, lower, same);
    - the horizon (minutes, day, weeks);
    - a confidence;
    - three Hinglish lines: what (kya hua), why (India aur NIFTY pe asar kyon), watch (aage kya dekhna hai).
- **Checked** (`MarketImpactAgent.Check`):
  - the impact is a whole number from 0 to 3, written as a number or as text;
  - for a 2 or a 3, every field is from its list;
  - each line is present and at most 160 characters;
  - every number a line states is in the headline or its summary. Grouping commas are ignored. Index names with
    digits (NIFTY 50, S&P 500) and a number straight after letters (Q2, FY27) are not stated numbers;
  - `repeatOf` names one of the stories the model was shown.

  An invalid record is never told.
- **Stocks and sectors** (owner, 16 Nov 2026: "kaunse stocks pe asar padega"): for a 2 or a 3, up to 5 NSE stocks and
  any sectors (banks, financials, it, oil-gas, auto, pharma, fmcg, metals, realty, power, telecom, aviation,
  capital-goods, cement, chemicals, defence, media), each with an effect (up, down, mixed).
  - A stock is kept only when the instrument master lists `NSE:<symbol>-EQ`.
  - A stock or sector the check cannot place is dropped quietly; the record is not made invalid for it.
  - The alert names them: "Stocks: ONGC neeche, INDIGO upar. Sector: aviation upar."
- **The tally** (owner, 16 Nov 2026: "sab ko tally karo"):
  - Every item, whatever its impact, names the told story it repeats (`repeatOf`).
  - When `Ai:Voice:Alerts:NewsTallyAt` (4) publishers carry a big story within six hours, Ira posts one update: "Update:
    yeh khabar ab 4 jagah hai (Reuters, CNBC, Mint, Al Jazeera): …".
  - Feeds of one publisher ("CNBC · Asia", "CNBC · World markets") count once.
  - 0 switches the update off.
- **The mausam card**, at `Ai:Voice:Alerts:MausamAt` (09:05 IST) on NSE trading days, to the news channel (or the owners
  while none is set). Empty switches it off. It holds, in this order:
  - **Today's call:** TEZ, AAM or SHAANT, from NIFTY's range forecast against its baseline (≥ 1.15× is TEZ, ≤ 0.85×
    SHAANT). The forecast's median and baseline, and the trend-day chance against its base rate.
  - **The one strategy line the tests support:** TrendRider at its defaults. Switching by regime failed its
    pre-registered test (private research, 16 Nov).
  - **The day's top three events,** with a suggestion (not tested) to keep new entries away from them.
  - **The night's big news:** stories rated big since the last close, not repeats, with the biggest one's line.
- **The world desks** (16 Nov 2026): the recorder also reads CNBC World markets, the New York Times (Business, World),
  the Guardian (Business, World) and Al Jazeera, each checked that day to answer with current items.
- **Told** by Ira, any hour ([Ira speaks first](#ira-speaks-first)).
- **Chat**: on AI → Assistant. It reads `get_news`, `get_quotes` and `get_forecasts`, and answers in Hinglish when
  spoken to in Hinglish.

### Fundamental Analyst

- **Reads** (`FundamentalAnalystAgent`): the corporate filings recorder's rows (`corporate_announcements`) of the last
  `Ai:NewsLookbackHours` (24), never the backfills. A filing is read only when code finds both:
  - it is a **results filing**: its subject says "financial result", or the scorer tagged it `results`, or a board
  meeting's outcome (or an integrated filing) says it approved financial results; never a trading-window notice, a
  board meeting intimation or other paperwork that only mentions results;
  - its stock is in the desk's **F&O universe**: a stock future still listed in the instrument master, or in the F&O
  bhavcopy of the last ten days; indices are not stocks.

  Every other filing is skipped and gets no report. The model reads the subject and the first 3,000 characters of the
  details.
- **When**: every `Ai:FundamentalEveryMinutes` (10), at most `Ai:FundamentalBatchSize` (3) filings a call, newest
  first. One report per filing (subject type `filing`, subject id the filing's id), like the News Analyst's.
- **Writes**: whether it is the results themselves; the period; each metric (revenue, net profit, EBITDA, EBITDA
  margin, net margin, EPS, net interest income, gross NPA, other) with its value, unit and the exact words it came
  from, the year-earlier figure with its own words, and the year-on-year change; the surprise (positive, negative,
  inline, unclear), judged from the stated changes alone, since no estimates are known; a summary.
- **Checked**: each quote is in the filing's text (case, spacing and typographic quotes ignored, as the News Analyst's)
  and the metric's value is a number written in it; a year-earlier figure the same; a year-on-year change written in
  the filing, or within 0.15 points of the change code computes from the two figures (the report keeps both); a
  surprise other than unclear needs at least one change behind it; no number in the summary that the filing and those
  changes do not hold. "Not the results themselves" is a valid answer. A cut-off or non-JSON answer leaves its
  filings to be read again.

### Where their reports go

- **AI → Reports**: every report, with the agent filter listing each analyst, its data laid out (the grades and
  levels, the lines, the bias and size with the facts cited, the metrics with their quotes) and the body.
- **The AI Trader's brief**: a `DESK ANALYSTS` section, after the news, with the latest `ok` report of the day of the
  Macro, Technical and Options/OI Analysts written at or before the brief's moment (`DeskAnalysts.BriefSectionAsync`).
  In a replay that moment is the replay's clock: a report written after the replayed moment never reaches it, and a
  day with none says "No analyst report was written for 7 Oct by 10:15 IST, the replay's clock." Live, with none yet:
  "None written yet today."
- **The daily digest**: one short section for each slot analyst that wrote anything about the digest's day (its
  reports, how many were ok, invalid or failed, and its latest view), and for the Fundamental Analyst the results
  filings read since the last digest (results come out after the close), with the positive and negative surprises.
- **Today**: each analyst in the AI section, on or off, with the day's report counts and its latest titles.
- **Their chats** (AI → Assistant, or `/technical`, `/options`, `/macro`, `/fundamental` on Telegram): see
  [Talking to the agents](#talking-to-the-agents).

## The checks around the AI Trader

Built 10 Oct, when the AI Trader began placing paper orders in its own account (owner: every AI part on). All three
**start switched on**: they call a model only when the AI Trader places something. Their records are `ai_reports` rows
like the scheduled agents', and each has memory (`Ai:MemoryAgents`) and a chat persona. The whole path is in
[AI Trader](ai_trader.md#how-a-plan-becomes-an-order).

| Agent | When | Reads | Writes | Its say |
| --- | --- | --- | --- | --- |
| Validator / Skeptic (`validator`, judge) | Before each AI Trader buy or strategy start the rules allowed, in live mode; asked three times, sampled (temperature 0.7) | The plan, the contract and its price, the rules' verdict, the market brief the plan rests on | ACCEPT or REJECT, the flaw, the brief's own words that show it, a confidence; one report per decision (subject `decision`) | Two REJECTs block the placement. No majority blocks it too: the desk **fails closed** (a provider down, answers not the JSON asked for, a REJECT whose quote is not in the brief, the agent switched off) |
| Risk Memo (`risk-memo`, judge) | After the Validator accepts, once | The plan, its price, the rules' verdict, what it loses at its stop, the owner's limits, the account's exposure | A memo, and fewer lots, a higher stop or a lower target; one report per decision | Code applies only a change that is tighter and still valid, and ignores anything looser. It never blocks: with no memo the plan goes on unchanged |
| Execution Reporter (`execution-reporter`, extract) | A scheduled agent: one AI Trader fill a minute, entry or exit, from the last two days | The fill, how it was priced, the position, the decision behind it | A note and a flag (clean, slipped, slow, check) beside code's numbers: slippage in rupees and per cent against the price the decision saw (the ask, its exit's bid, the stop or target), the time to fill, the stop and target as placed; one report per fill (subject `order`) | None: it reads fills after they happen. A note with a number not among the facts is `invalid`, code's numbers kept |

The Validator and the Risk Memo are asked by the AI Trader itself, outside its book gate, not by the scheduler, so
they have no "Run now"; the Execution Reporter has one (`POST agents/execution-reporter/run`, `{ subjectId }` an AI
Trader order's id, or none for the next fill due). Other users' fills are never reported. On Reports a decision's
records link to the AI Trader's panel and a fill's to its manual book.

## The Phase 4 agents: words over what code measured

Three agents whose input is a table code computed and whose answer is held to it. The model never reads the
database; it triages, judges or words what it is handed, and plain code checks every id, quote and number it writes
(`AiFactCheck`) before the report counts as `ok`:
- **Quotes** must be in the source's text, case, spacing and typographic quotes and dashes aside, as for the News
  Analyst.
- **Numbers, times and dates** the model writes must be in what it was handed (the system prompt and the question):
  the same value, its sign, rupee mark, Indian or Western grouping and a per cent sign aside, or a value that rounds
  to it at the decimals written ("75%" for 75.2%, "₹1,18,028" for −118028). A year cited from a date in the tables
  counts ("2020-23" from "2020-09-01"). The integers 0 to 10 always pass: they count the answer's own parts. A number
  the model computed or made up fails the report, which is kept as `invalid` with the model's text.

All three are on from the start, work outside the session (`AiAgentHours.InSession`: never 09:00–15:45 IST on an NSE
trading day by the exchange calendar, so a weekday holiday is free and a weekend special session is not), keep
`ai_reports` with subject type `check` and a subject of their own, have memory (`Ai:MemoryAgents`), a chat persona
with chat tools, and a Telegram command. A turn-away for capacity is not counted as a try, as for the Trade Reviewer.
`POST agents/{key}/run` runs each now (a day or a week for the curator and the researcher, a circular's id for the
triage).

### Data Curator

Finds broken inputs before anything relies on them (`DataCuratorAgent`, `DataCuratorChecks`, extract tier).

**When.**

| Pass | Subject | Due |
| --- | --- | --- |
| Night | `night:yyyy-MM-dd`, the trading day checked | 20 minutes after that day's archive is due (`ArchiveSchedule.DueAtIst`: 23:50 IST, or 20 minutes after MCX's close when later, so 00:10 or 00:35), once the archive's marker (`archive.candles.lastDay`) has reached the day; the India VIX check runs in the archive's tick, so its gaps are in. If the archive has not finished two hours later, the pass runs anyway and the lag is a finding. A night pass missed (the API down) is made at the next chance outside the session. |
| Morning | `morning:yyyy-MM-dd`, today | From `Ai:DataCuratorMorningIst` (08:00) to 09:00 on NSE trading days only; it checks the trading day before and today's expiries. Missed, it is skipped: it exists for before the open. |

**What code checks** (each query names its symbol, or underlying and expiry, and one day, on the indexes those tables
have for exactly these reads):

| Kind | Check | Finding when |
| --- | --- | --- |
| `archive` | The archive's marker | The day checked is not archived |
| `vix` | `archive.vix.reportedGaps`, kept by the nightly VIX check | Any day the vendors could not fill |
| `candles` | NIFTY 50, NIFTY BANK, SENSEX and India VIX candles at 1 and 5 minutes against the day's session, by the backfills' coverage rule (`VixBackfillPlan.Classify`: 90%, a bar in the first five minutes and the last fifteen) | A gap, or holes of 5 bars or more at 1 minute (2 at 5); a VIX day already reported is one finding |
| `replay` | The 1-minute `live_bars` of the indices a replay plays (`MarketReplayService.CoverageSymbols`, as the Replay days list counts them) | 5 or more session minutes missing, with the longest gaps |
| `chain` | The option chain's captures minute by minute (`Ai:DataCuratorChainUnderlyings`: NIFTY, BANKNIFTY, SENSEX), for the master's nearest expiry the poller captured most | 5 or more minutes missing or a gap of 5 minutes, listed; none at all while the day before had some. An underlying captured on neither day is not followed by the poller and is left out |
| `feed` | Feed heartbeats (`ingestor_statuses`) of the last 7 days | No heartbeat in the session; a feed that went silent mid-session and never came back; a feed in error in the last day |
| `quotes` | Recorded indices, stocks and futures (options left out: a far strike may not trade all day) | No quote in the session |
| `watchlist` | Recorded contracts against the instrument master | Expired and still recorded |
| `expiry` | NIFTY, BANKNIFTY and SENSEX's next option expiry in the master, for today | None in 60 days; one on a day the exchange calendar closes; one the expiry rule (`expiry_rules`, weekly or last weekday of the month, moved back over a holiday) does not expect |

Each finding has a stable id (`candles:NIFTY:1m:2026-09-30`), its facts in words with their numbers, what reads that
data (backtests on NIFTY, the 08:50 forecasts, ChainFlowBuy's historical chain, the AI Trader's brief…), and the fixes
allowed for it, from a fixed list (`DataCuratorChecks.Actions`: archive again, run the VIX check, backfill from the
broker, import Dhan's index history, restart the feed, check the chain poller, refresh the instrument masters, fix the
expiry rule, check the holiday calendar, prune the recording list, nothing).

**What the model does.** For each finding: a severity (high, medium, low), what breaks if it is ignored, naming the
finding's own readers, and one fix from the finding's own list. The answer fails its check when it names an id the
checks did not record, leaves one out, picks a fix not on the finding's list, or writes a number not in the findings.
A pass that finds nothing asks no model and is written as it is ("nothing wrong").

**Where it shows.** The Reports tab (findings, severity, what breaks, what to do, and the list of what was checked);
Today's **Needs a look**: the high findings of the latest good pass of the last 36 hours (the morning pass supersedes
the night's); a line in the next daily digest.

### Compliance Triage

Reads the week's circulars (`ComplianceTriageAgent`, extract tier), recorded once a day by the circulars recorder
([Market intelligence](market_intelligence.md#sebi-nse-and-bse-circulars)).

- **When.** From `Ai:ComplianceDay` (Saturday) at `Ai:ComplianceAfterIst` (10:00 IST), every circular recorded before
  then and within `Ai:ComplianceLookbackDays` (21) that has no settled report, `Ai:ComplianceBatchSize` (2) a
  scheduler minute. A circular recorded during the week waits for the next Saturday; a Saturday the API missed is
  caught up at the next chance outside the session. A circular whose text was read again whole
  (`regulatory_circulars.TextRereadUtc`, after its report) is triaged again at the next chance outside the session,
  whatever the day, at most once every 15 minutes while no model answers.
- **What it reads.** Each circular's source (SEBI, NSE, BSE or FYERS), number, date, department, title and up to
  12,000 characters of the text read from its document; a longer text is handed over as its first 9,000 characters
  and its last 3,000. A circular whose document gave no text is handed over with a note to judge on its title. Until
  18 Oct 2026 it was 2,500 characters: SEBI's circular of 15 Oct on market timings says "3:45 p.m." at character 3,301
  and "December 07, 2026" at 9,549, and its triage missed both.
- **What it answers**, per circular (subject `circular:<id>`): applies to this desk (yes, no, unclear), the area
  (retail algo, F&O contracts, risk and margins, market hours, settlement, data and APIs, other), why, what would have
  to change, and the exact words it rests on. When it applies, also `effectiveDates` (`[{date: "yyyy-MM-dd", what}]`)
  and `deskChanges` (concrete changes to session times, settlement, lot sizes, margins, freeze quantities and broker
  or API rules, the times and numbers as the circular writes them). The prompt says what the desk is: paper orders
  that never reach an exchange, its own algorithms on its own server, broker data APIs, no clients, not a broker or an
  algo provider; and that a circular to the exchanges that moves market hours or settlement changes the desk too.
- **The check.** The verdict and area from the lists (of several areas named, the first listed), a change named when
  it applies, the quote found in the text as handed over (the title, the number and the excerpt; case, typographic
  marks and spacing aside, and a quote stitched from passages passes when every passage is there, as the Validator's
  does), and every date and time in the effective dates, the desk changes and the change written in that text
  (`CircularFacts`: "December 07, 2026", "7th December 2026", "07-12-2026" and "2026-12-07" are one day; "3:45 p.m."
  and "15:45" are one time). Each effective date must be a yyyy-MM-dd day the text writes, with what takes effect. A
  record that fails, or that the answer left out, is sent back once with what failed (`repairedFrom` in the data);
  only an answer that passes is kept. A batch cut off at the token limit is failed and read again.
- **Where it shows.** The Reports tab, linked to the circular's page or document, with the dates, the desk changes
  and **Mark handled**; Today's Needs a look lists those that apply from the last 7 days and are not handled, with
  when they take effect; the digest's line counts them and names the ones that apply.
- **The alert** (`ComplianceAlerts`). A report that is ok, dated (`format` 2) and says yes is told once, directly:
  the title, the source and number, "applies to the desk", the dates, the desk changes and the link, to Telegram's
  Desk System channel, and spoken by Ira to each linked owner (an `IraDesk` event of kind `compliance`). A
  `compliance_follow_ups` row is written first, unique per circular, so a second triage, a re-read or a "Run now"
  sends nothing; the agent's next pass catches up a report written while the API went down. Never for does not apply
  or unclear, and never for a report written before 18 Oct 2026 (it has no dates). A report written on a text the old
  cap cut short waits for the text read whole and the triage written again on it, so the one alert carries the dates.
- **Handled.** `POST /api/Ai/compliance/{reportId}/handled` with `{"note": "…"}` (admin; the note is required, at most
  2,000 characters) keeps who, when and what was done; a circular handled before its alert went is never alerted.
  `GET /api/Ai/compliance` lists every circular that applies with its dates, desk changes, alert and handled mark: the
  checkup's [Rule changes ahead](checkup.md) reads it.

### Strategy Researcher

Reasons over backtest output, never a live change (`StrategyResearcherAgent`, `StrategyResearchData`, judge tier).

- **When.** On `Ai:ResearchDay` (Sunday) from `Ai:ResearchAfterIst` (11:00 IST), one note a week (subject
  `week:yyyy-MM-dd`, the Sunday). A Sunday the API missed is written at the next chance that week, never inside a
  session, so a Sunday special session waits too.
- **What code computes.** The week's finished backtests (`OfflineReplay` runs created in the 7 days before the cutoff,
  completed or stopped, at most 300): strategy, underlying, window, which periods it covers (holdout 2020-09-01 to
  2023-12-31, design 2024–2025, recent 2026 on), closed trades, net as the Backtests list shows it, per trade, win
  rate, tunable settings (the strategy's own parameters and each rule set in its risk, filters, limits, exits and
  contract blocks; lots, underlying and the cost model are not tunables) and a hash of them per configuration. Each
  strategy's paper runs of the last 30 and 7 days from the Trade → History builder, recaps and alert runs left out,
  net after charges. Each strategy's spec, its Idea and Limitations sections. And per strategy the overfitting checks:

  | Check | Concern when |
  | --- | --- |
  | `sample` | Fewer than 30 closed trades in the week's backtests |
  | `tunables` | Fewer than 10 trades per tunable setting |
  | `holdout` | None of its backtests touched 2020-09 to 2023-12 (the rule from [SmcStructureBreak](../strategies/SmcStructureBreak.md): a 2024–26 result is not believed until it is run, unchanged, there); or the holdout lost |
  | `in-vs-out` | Per trade on a later or held-out window under half the design years', or below zero |
  | `paper-vs-backtest` | Paper per trade after charges under half the backtests', or below zero (unknown under 20 paper trades) |
  | `configs` | 5 or more configurations tried in the week |

- **What the model writes.** Per strategy, a verdict (concern, fine, unknown) and a sentence on each of its checks, and
  at most 3 ideas, each a backtest to run (period, underlying, settings) with the numbers that suggest it.
- **The check.** Strategies and check ids from the tables, at most three ideas, none a live change ("go live",
  "deploy" and their like fail it), and every number in the tables. A week with no backtest and no paper run asks no
  model.
- **Where it shows.** The Reports tab, and the latest note's ideas above the list there; the digest's line on the day
  it is written.

## Docs search

`AiDocIndexer` keeps `ai_doc_chunks` in step with the repo's `docs/`: the public module docs and strategy specs.

- **When.** At start and every six hours.
- **Passages.** Each file is cut into passages at its sections, each under 1,500 characters. A passage carries its
  heading trail ("AI workspace › Desk tools"); HTML comments are left out.
- **What is embedded.** Only passages that are new or changed, with the active model ([Embeddings](#embeddings)). A passage another
  model embedded is embedded again. A deleted doc's passages are removed.
- **Text first.** A new or changed passage is saved before it is embedded, so it can be found by its words while no
  model answers. It waits with no model's name, and every run tries the waiting passages again.
- **Audit.** A run that did something is one row on the Calls tab (agent `doc-index`, source `index`).
- **Scale.** On 30 Sep: 1,297 passages from 56 docs, embedded in 45 s.

`AiDocIndex` holds the vectors in memory (about 16 MB) and ranks every passage by cosine against the question, which
is embedded as a query. `search_docs` gives the Assistant the closest passages; `GET search?q=` shows the same, with
what the index holds.

### When no embedding model answers

Search and memory then go by words (`AiWordSearch`, BM25 in memory: no model, no network). It is weaker: a passage or a
note is found only when it shares words with the question. It started on 31 Dec 2026, after NVIDIA's hosted embedding
models had answered nothing since 12 Dec ("DEGRADED function cannot be invoked"; the older ones 404).

- **When it steps in.** The model fails, it failed in the last ten minutes (`AiEmbedder.RetryAfter`), or no passage has
  a vector. Search tries the model again after that; the indexer tries on every run. The first answer brings search by
  meaning back, with nothing to switch.
- **Memory.** Past the budget, memories are ranked by the words they share with the question; the newest fill what is
  left.
- **Where it shows.** A notice on AI → Overview and AI → Memory, with the date the model last worked and what it says
  now (`state` in `GET embeddings`); a line over the docs search's results (`byWords` in `GET search`) with how many
  passages wait; and a note inside `search_docs`, so the Assistant searches again with the docs' own words.

## The Assistant check

After 16:40 IST on NSE trading days (`Ai:AssistantCheckAfterIst`; exchange holidays are skipped), `AssistantCheckAgent` reads the desk through the
Assistant's own tools and turns what it finds into up to a dozen questions with known answers:

- the day's run count;
- the worst run's id, net and charges;
- the total net;
- open legs;
- live incidents;
- the latest checkup's verdict;
- NIFTY's PCR and max pain;
- the forecasts issued;
- one sum.

A question whose answer the desk does not have that day is left out.

Each question goes to the Assistant in its real configuration (source `check`). Plain code grades it:

- Numbers are read the way the desk writes money: ₹1,10,132.75, −110,132.75, 1.1 lakh, 59.8k.
- Citations, times and dates are removed first. Without that, a count of 10 would match a citation's "20:10".
- The answer is read from the tools again after the model answers. An MCX run still trading after the NSE close
  moves the day's money while the model reads it, so a figure anywhere between the two readings passes, and a
  worst run that changed passes as either id. The report shows both readings as "before → after".

The day's result is one report (agent `assistant-check`, subject `check`), which passes at 80%. A model or prompt
change that makes the Assistant misread the desk shows up the same evening. It runs while the Assistant is on and
`Ai:AssistantCheckEnabled` is true. `POST agents/assistant-check/run` runs it now.

## The Assistant exam

The check asks about today, so its answers move and its questions change daily: one day's score cannot be set
against another's, and a dozen questions cannot tell an improvement from luck. `AssistantExamAgent` is the measure
that compares week to week.

**The bank** (`ai_exam_questions`) holds questions about finished NSE trading days. The answers come from `get_runs`
for that day, the tool the Assistant uses, and are frozen once written. Each day gives about 15:

- its run count, net after charges and winners;
- the lowest and highest run by id (left out on a tie, or when the list is capped);
- each account's net, when there is more than one account;
- for the worst, middle and best run: its net, charges and closed trades.

Six fixed arithmetic questions join them, such as option P&L with a stated lot size, and net from gross and
charges. One day in four is **held out**, chosen by a hash of the date, so the choice never changes. Nothing is
learnt from the exam, so held-out days stay unseen by lessons, memories and examples.

**A sitting** (`ai_exams`, `ai_exam_answers`):
- It starts on `Ai:ExamDay` (Sunday) after `Ai:ExamAfterIst` (10:30), at most once a day, and never asks while NSE
  trades.
- New finished days in `Ai:ExamLookbackDays` (45) are added to the bank first.
- It takes up to `Ai:ExamMaxQuestions` (150): the questions with the lowest hash of their text, a stable sample. It
  asks each `Ai:ExamRepeats` (3) times: every question once, then every question again.
- It asks `Ai:ExamAsksPerTick` (2) a scheduler minute. At 2, the exam stays at 20 asks in ten minutes, under
  `Ai:PerUserPer10Min` (30), which counts the exam as one user; at 3 it would sit on the cap. The other agents keep
  their turn.
- Every ask is a row, so a restart carries on where it stopped.

Before each ask the day's answer is read again. A question whose answer reads differently now is set aside
(`moved`) and listed, not failed; recap runs leaving a day's totals did that on 1 Oct. A provider that gives no
answer (`no-answer`) counts neither way. Grading is the check's, after the day the question names ("1 Oct 2026") is
taken out of the answer, since a count could match its "1".

**The score** is one report (agent `assistant-exam`, subject `exam`, subject id the exam's id):
- pass@1 over all answered asks;
- pass^k over the questions answered right every time;
- each for practice and held-out separately, and per question type;
- the questions answered wrong at least once.

Today's learning section shows the latest one. `POST agents/assistant-exam/run` starts an exam, or carries on the
open one, and the scheduler asks the rest. It runs while the Assistant is on and `Ai:ExamEnabled` is true. About 450
asks, a few hours on the free tier.

## The Assistant on Telegram

The desk's bot answers its linked owner in a private chat, as the Assistant tab does (`TelegramAssistant`).

- **Linking.** The console hands the admin an eight-character code (`POST telegram/pair`, 32 letters and digits that
  cannot be misread), valid ten minutes and used once. Sent to the bot as `/pair CODE`, it links that Telegram account
  to that console user, kept in `system_settings`.
  - **Wrong codes:** one Telegram account gets five, then is ignored for an hour. Twenty from anyone drop every
    outstanding code (`TelegramPairing`).
  - **Which links count:** only those of an active admin. Revoking an account's sessions deletes its links.
- **Everyone else.** Strangers get "This bot is private." to `/start` and nothing else. Group chats are ignored: the
  bot posts the desk's notices there.
- **Questions.** Each goes through the gateway as the Desk Assistant (source `telegram`), with the chat's last turns
  for half an hour. `/new` starts over and `/unlink` leaves. `/trader`, `/reviewer`, `/news`, `/incident`,
  `/technical`, `/options`, `/macro`, `/fundamental`, `/data`, `/compliance` or `/research` before a question asks
  that agent instead ([Talking to the agents](#talking-to-the-agents)). A voice note is written down and asked the
  same way, and answered by voice too ([Voice](#voice-jarvis)).
- **Alerts.** Ira also speaks first: the AI Trader acting live, risk stops, high and critical incidents, and two
  briefings a trading day ([Ira speaks first](#ira-speaks-first)). `/alerts on`, `/alerts off` and `/alerts` set and
  show them for that owner.
- **Answers.** The bot shows "typing…" while the model works. It answers in Telegram HTML, with tables and code in
  monospace and only `& < >` escaped. If Telegram refuses the HTML it sends plain text. The model, the seconds and
  the call number go under each answer.
- **Polling.** Updates are read by long polling, with the offset kept in settings, so a restart does not answer
  twice. Only one program may read a bot's updates; nothing else on the desk reads this one.
- **Settings.** `Ai:TelegramAssistantEnabled` turns it off. `GET telegram` shows whether it runs, the bot's name and
  the linked accounts; `DELETE telegram/owners/{id}` unlinks one.
- **Teaching.** 👍 and 👎 sit under every answer. After a 👎 the bot asks "What should it have said?", and a reply to
  that message becomes a correction of the agent that answered. `/remember …` saves a note for the agent the chat is
  talking with, `/memory` lists what it reads, and `/forget N` retires memory MN. After the daily check, one message lists the lessons it tested, those learned and
  those dropped, with nothing to answer. A button pressed by anyone but a linked owner does nothing.
- **Actions.** When the Assistant proposes one, the bot sends the summary code wrote and "Type your PIN to confirm, or
  /cancel." A typed PIN is deleted from the chat, checked and carried out before any model is asked; `/pin` sets or
  changes it ([Actions (with a PIN)](#actions-with-a-pin)).

## Voice (Ira)

The owner asked for an assistant "like Iron Man's Jarvis", then chose a name of its own: Ira. He can give it another at
any time with `/name <name>` on Telegram (2 to 20 letters), kept in `system_settings` as `ai.voice.name` over
`Ai:Voice:Name`, and used from the next voice note; `/name` alone says the current one.

The linked owner can ask by voice (owner, 11 Oct 2026): a Telegram voice note in Hinglish, for example "Ira, aaj ka
P&L kya hai?", is answered like a typed question, in text and, when Amazon Polly may be asked, in a short spoken reply
(`TelegramVoice`). The same voice answers on the console's AI → Assistant ([On the console](#on-the-console)).

Both go through one shared service, `AiVoiceService`: the speech-to-text call (Amazon Transcribe streaming, or Voxtral
behind a setting; [Speech-to-text](#speech-to-text-amazon-transcribe)), the spoken-text shortening
(`VoiceText.Spoken`), the Polly call with its one-hour back-off, and the `voice-transcribe` and `voice-speak` rows. Each side brings its own audio and words its own replies: Telegram downloads
and decodes its voice notes; the console records WAV in the browser. The name (`ai.voice.name` over `Ai:Voice:Name`)
and the back-off are the service's, so they are the same on both: a name set with `/name` is heard on the console
from its next recording, and a Polly refusal seen on either side pauses spoken replies on both.

How one voice note flows:

1. **Who and how long.** Only a linked owner's private chat. A stranger's voice note gets nothing, as a stranger's
   question does. A note over `MaxSeconds` (120) or `MaxBytes` (2 MB), by Telegram's own figures, gets a polite
   refusal and is not downloaded. An OGG or WAV audio file is taken too, and an MP3 one while Voxtral writes speech
   down (the desk cannot decode MP3 into the PCM Amazon Transcribe takes, so it is refused in words before download);
   other audio is refused in words.
2. **Download.** `getFile`, then the file's URL, with the bot's token, read to at most `MaxBytes`. Neither URL is
   logged.
3. **Decode.** A voice note is OGG/Opus, so it is decoded in-process to 16 kHz mono 16-bit WAV (`OggOpusDecoder`):
   Concentus decodes it at 48 kHz and its Speex resampler takes it to 16 kHz. Concentus asked for 16 kHz directly
   returned silence for a 48 kHz note at 24 kb/s (Opus's hybrid mode), so it is never asked that. For Amazon
   Transcribe the WAV's sound is then taken as raw PCM (`PcmAudio.FromWav`, which also mixes down and resamples a WAV
   audio file of any rate, width or channel count through the same resampler). No ffmpeg, no process, nothing on
   disk. The packages are pure managed code: Concentus 2.2.2 (BSD-3-Clause, the Opus licence) and Concentus.Oggfile
   1.0.7 (MIT).
4. **Transcribe.** Amazon Transcribe streaming in `ap-south-1`, Hindi and English told apart by Transcribe itself
   ([Speech-to-text](#speech-to-text-amazon-transcribe)). It takes no instruction: Hindi comes back in Devanagari,
   English in Latin letters, and the desk's own words (strategy names) are not hinted. With
   `Ai:Voice:TranscribeProvider` set to `voxtral`, Mistral's Voxtral Small (`Ai:Voice:TranscribeModel`) on Bedrock's
   OpenAI-compatible endpoint in `Ai:Bedrock:Region` is asked instead, one request, not streamed, the audio inline as
   base64, signed like the open models (`BedrockOpenChatClient.TranscribeAsync`). Its instruction asks for the words
   verbatim, Hindi in Roman script, then lists the desk's words: the strategies' names as said ("Ghost Tangent
   Crossings", "Fulcrum Straddle Buy"), from the strategy catalog, or from the morning plan when the catalog does not
   answer within 3 s, and NIFTY, BANKNIFTY, SENSEX, P&L and Ira. Without them "Fulcrum" came back "Phalacrom" and
   "Ghost" came back "GOAT". Voxtral Mini answered the question instead of writing it down, so it is not used.
5. **Heard.** The bot first sends `🎙 "…"` with the transcript, so a mishearing shows before the answer it led to.
6. **Asked as typed.** The transcript goes through the same handling as typed text: the chat's agent, its
   conversation, memories, tools and chains, 👍 and 👎, and a voice reply to "What should it have said?" is a
   correction. A transcript that starts with an agent's prefix word, after an optional address ("Ira", "Hey Ira",
   "इरा"), is that prefix: "Trader, why did you buy?" or "slash trader …" is `/trader why did you buy?`, and
   "Trader." alone switches to it. The address is found by sound, as hands-free finds it, so Devanagari counts. No
   other command is ever run by voice: a leading slash is dropped, so "/new" or "/unlink" heard is a question. The
   prefix word itself must come out in Latin letters; one written in Devanagari is asked as is, and so is any Hindi:
   the answering model reads Devanagari.
7. **One line in the prompt.** A voice question's prompt gets one line after the agent's own (`AiAskInput.PromptNote`):
   it was a voice note written down by machine, so a name may be misheard, and the owner may call it Ira
   (`Ai:Voice:Name`; empty leaves the name out). No persona is rewritten.
8. **Spoken reply.** After the text, the answer's spoken version goes to Amazon Polly in `ap-south-1` (voice Kajal,
   neural, `en-IN`) and comes back as MP3, sent with `sendVoice`. The spoken version drops tables, code, links, URLs,
   tool citations and Markdown, keeps numbers as written, and is cut at a sentence to `MaxSpokenChars` (600). When the
   answer had a table or code, or was cut, it ends with "Full details are in the text above."

### On the console

The same voice on the web console (step 2, 11 Oct 2026): a mic beside Ask, and a "Speak replies" switch.

**Talk.** The browser records the question with the Web Audio API and makes 16 kHz mono 16-bit WAV itself
(`web/src/lib/wav.ts`, `micRecorder.ts`): MediaRecorder would give webm, ogg or mp4 depending on the browser, and
the API reads WAV only (Amazon Transcribe is sent its sound as PCM; Voxtral took WAV or MP3). The samples come from
an AudioWorklet (`pcmTap.worklet.js`, served from the console's own origin, as the content-security policy requires),
or from a ScriptProcessor where a browser has no worklet.

- Hold the mic and speak: letting go sends. Or click it (Enter or Space from the keyboard): it records until Send;
  the mic again, or Esc, cancels. It stops at two minutes and sends what it has.
- The composer shows the clock and a level meter while it records, then "Writing it down…".
- A refused or missing microphone is said in words, with what to do (allow it in the address bar; connect one; close
  the app holding it; the console must be on https).
- The transcript is then asked **exactly as a typed question**: the same agent picker, conversation, tools, memory
  and rendering. It shows as a sent question marked "🎙 heard", with a link to its transcription's call. It gets no
  prompt line of its own (Telegram's voice line is Telegram's), and it never runs a command: "/remember …" heard is
  asked, not saved. If the transcript arrives while another answer is still streaming, it waits in the box.

**Speak replies.** Off by default; the choice is the viewer's, kept in this browser (`localStorage`, where allowed).
When on, the newest answer is read aloud once it finishes: the page asks the API for its spoken version and plays it
through one audio element, with a Stop control. A new question, a new recording or Stop stops it. When the API answers
503 (Polly not permitted, or spoken replies switched off), the page says so once and stops asking until the wait the
API gave (ten minutes without one); switching Speak replies off and on again asks at once.

**The endpoints** (`api/Ai`, admin only like every AI endpoint):

- `POST voice/transcribe?conversationId=c-…`: the body is the recording, `Content-Type: audio/wav`. At most
  `ConsoleMaxBytes` (4 MB, a separate limit from Telegram's 2 MB: two minutes of this WAV is 3.75 MB) and `MaxSeconds`
  (120), read from the WAV's own header. It counts toward the asker's AI rate limit as a typed question does (429 with
  Retry-After). Returns `{ text, callId, seconds }`. Refusals are words in `{ error }`: 400 not WAV, empty or too short;
  413 too large or too long; 415 another type (webm, ogg); 429 the limit; 502 the model could not make it out (with its
  `callId`); 503 voice switched off. A refusal before the model is asked writes no row.
- `POST voice/speak`: `{ text, callId? }` returns `audio/mpeg` (header `X-Ai-Call-Id`: the spoken reply's row). The
  text is shortened as Telegram's is (no tables, code, links or citations; cut at a sentence to 600 characters; "Full
  details are in the text above."). `callId`, the answer's own call, puts the row in its conversation (404 for a call
  that does not exist). Polly without the role's permission is a 503 saying so, with Retry-After, and Polly is not
  asked again for an hour, from the console or Telegram. 503 too when `Enabled` or `SpeakReplies` is off; 422 when
  nothing in the answer can be said aloud; 502 for any other Polly failure.

- `POST voice/transcribe?wake=1`: a hands-free utterance ([Hands-free](#hands-free)). The same body, limits and
  refusals, plus `{ addressed, question }` in the answer; its own budget (429 past `HandsFreePerMinute`) instead of
  the question limit; 503 when `HandsFreePerMinute` is 0.
- `GET voice`: `{ name, enabled, speakReplies, handsFreePerMinute }`, for the page's switch and its "Listening for
  Ira".

The console's rows are the same agents with source `console`, the signed-in user as `RequestedBy` and `UserId`, and
the page's conversation id, so the Calls tab shows a spoken question next to the answer it led to.

### Hands-free

Step 3b (11 Oct 2026): the owner sits at the desk and says "Ira, …" without touching anything. A **Hands-free** switch
beside the mic, off by default and kept per viewer in this browser (`localStorage`, where allowed). Turning it on asks
for the microphone once and keeps it open; a small line in the composer says "Listening for Ira" with a live level
(`aria-live`, so a screen reader hears the state change). Turning it off, or leaving the page, lets go of the
microphone. With it left on, a reload opens the microphone again; where the browser holds audio back until a click
(its autoplay rule), the line says so and the first click or key press anywhere starts it.

**Cutting the stream into utterances** (`web/src/lib/vad.ts`, pure functions, tested in `vad.test.ts`). Frames of
20 ms; each frame's loudness is its RMS in dBFS against a noise floor that follows the room (down at once to a quieter
frame, up slowly to a louder one, almost not at all while someone speaks; the first 400 ms only learn it).

| Parameter | Value |
| --- | --- |
| Start | 150 ms of frames 10 dB over the floor and over -50 dBFS; a frame within 6 dB of the floor starts the count again |
| End | 700 ms of frames within 6 dB of the floor |
| Kept | 300 ms before the start (pre-roll) and 300 ms of the silence after |
| Shortest | 0.6 s of speech; anything shorter (a cough, a click) is dropped |
| Longest | 20 s; sent as it is, and the rest of that stretch is ignored until the next silence |
| Steady noise | a stretch whose frames spread under 2.5 dB (a fan, an air conditioner) is dropped |

**The wake check is the server's.** Each utterance goes to `POST voice/transcribe?wake=1` as 16 kHz WAV. After writing
it down, the API checks whether it was said to the assistant (`VoiceText.Wake`): the current name (`ai.voice.name`
over `Ai:Voice:Name`) must come first, starting within the first three words, after any of hey, hi, hello, ok,
okay, suno, suniye, arre or oye. Words are compared by how they sound (`VoiceText.WakeKey`), for any name:

- case and punctuation do not matter ("IRA!!!");
- Devanagari is written in Roman letters first (इरा is "iraa", so it is Ira; हे and अरे are greetings);
- the spellings a speech model mixes up are one: ph/f, an h after a consonant, w/v, z/j, y/e/i, o/u, ai/i, au/u,
  doubled letters, a final h. So "Eera", "Irah", "Aira", "Ayra", "Era" and "Iraa" are all Ira; "Ara", "Hira", "Iran"
  and "Are" are not;
- a name of five or more sounds also matches with one sound wrong ("Jervis" for Jarvis); a shorter one must match
  exactly;
- the name may come split over two words ("I ra"), and an "ji" after it is part of the address ("Ira ji, …");
- `Ai:Voice:NameAliases` adds spellings of its own, for a nickname or a mishearing seen on the Calls tab.

"Ira, aaj ka P&L kya hai?" and "Hey Ira, what is today's P&L?" are addressed; "What is the P&L, Ira?" (name not
first) and "Hey hey hey Ira" (name fourth) are not. The answer adds `addressed` and `question`: the transcript after
the name, its first letter capitalised ("Aaj ka P&L kya hai?").

- **Addressed:** the page asks `question` exactly as the mic does, marked "🎙 heard hands-free".
- **The name alone** ("Ira."): the line says "Yes? Say the question.", and the next utterance within 8 s is written
  down as a mic recording (no wake check, counted as a question) and asked.
- **Not addressed:** nothing in the conversation; a faint "Heard something, not addressed" for 2 s. The row is still
  written (agent `voice-transcribe`, source `console`, outcome `ok`, line `[hands-free utterance, …; the audio is not
  kept]`), its summary starting "not addressed: ", so the Calls tab shows what hands-free heard and ignored. The audio
  is never stored.

**Not hearing itself.** The microphone is opened with echo cancellation, noise suppression and automatic gain, and
listening pauses while a spoken reply is fetched or played, while an answer streams (in any agent's conversation),
while the mic button is recording or its recording is being written down, and while the agent cannot be asked. It
resumes 0.6 s after, so the tail of a reply is not taken for the owner. Anything half-heard when a pause starts is
dropped. It also pauses while the tab is hidden.

**Cost.** Each utterance is one transcription, whether or not it was said to Ira: talk at the desk, a phone call or a
TV all cost calls. So utterances have a budget, `Ai:Voice:HandsFreePerMinute` (6) per user per minute, enforced by the
API (429 with Retry-After) and kept by the page itself, which pauses with "Paused: too much speech" and a countdown
before the API has to refuse. The budget is their own: the question limit (`PerUserPer10Min`, 30 in ten minutes)
would be spent by six a minute in five minutes of talk, and would then refuse the owner's typed questions too. An
addressed question still counts toward the question limit when it is asked, as a typed one does. At six a minute, an
hour of constant talk is at most 360 transcriptions of up to 20 s each: two hours of sound, about $1.20 at Amazon
Transcribe's list price in Mumbai.

**Graceful states.** A refused microphone, no microphone or an http page turns hands-free off with the reason (and
what to do). Voice switched off (503), a signed-out session, or an API from before hands-free (no `addressed` in the
answer) turn it off with the reason. The switch is disabled, with a title saying why, when `GET voice` fails (an
older API), when the desk has voice off, or when `HandsFreePerMinute` is 0. A check that fails (the model, the
network) is a faint note for 4 s; three in a row turn it off.

The server lets the console's own pages use the microphone (`Permissions-Policy: microphone=(self)`; the browser
still asks the viewer) and play a `blob:` audio URL (`media-src 'self' blob:`).

| `Ai:Voice` | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Off: a voice note gets one line asking for the question typed, the console's voice endpoints answer 503, and nothing calls AWS. `.env`: `AI_VOICE_ENABLED=false` |
| `TranscribeProvider` | `transcribe` | What writes speech down: `transcribe` (Amazon Transcribe streaming) or `voxtral` (Voxtral on Bedrock); anything else fails each transcription with a reason naming this setting. `.env`: `AI_VOICE_TRANSCRIBE_PROVIDER=voxtral` |
| `TranscribeRegion` | `ap-south-1` | Where Amazon Transcribe is asked; the role's permission is limited to it |
| `TranscribeLanguages` | `hi-IN,en-IN` | The languages Transcribe may hear: two or more are identified, one is fixed |
| `TranscribeIdentifyMultiple` | `true` | On: `identify-multiple-languages` (switching within a recording). Off: `identify-language` (one for the recording) with `TranscribePreferredLanguage` |
| `TranscribePreferredLanguage` | `hi-IN` | Sent only with `identify-language`, as the API reference allows |
| `TranscribeUsdPerSecond` | 0.0001667 | Transcribe's standard streaming price in Mumbai, for the cost line |
| `TranscribeModel` | `mistral.voxtral-small-24b-2507` | Voxtral's model, by Bedrock's id, when `TranscribeProvider` is `voxtral` |
| `SpeakReplies` | `true` | Off: answers are text only, on Telegram and on the console (whatever the viewer's switch). `.env`: `AI_VOICE_SPEAK_REPLIES=false` |
| `PollyVoice`, `PollyEngine`, `PollyLanguage`, `PollyRegion` | `Kajal`, `neural`, `en-IN`, `ap-south-1` | The spoken reply's voice |
| `PollyUsdPerMillionChars` | 16 | Polly's neural list price, for the cost line |
| `MaxSeconds`, `MaxBytes` | 120, 2 MB | The longest note or recording listened to, and the largest Telegram note |
| `ConsoleMaxBytes` | 4 MB | The largest console recording (uncompressed WAV) |
| `MaxSpokenChars` | 600 | The longest spoken reply |
| `Name` | `Ira` | What the owner may call the assistant |
| `NameAliases` | empty | Other spellings that count as the name in a hands-free utterance |
| `HandsFreePerMinute` | 6 | Hands-free utterances one user may have written down a minute (each is one transcription); 0 switches hands-free off |

**Records.** Each transcription is a row on the Calls tab (agent `voice-transcribe`, source `telegram` or `console`,
model `amazon-transcribe`, provider "Amazon Transcribe") with the parameters in words, the transcript and the seconds.
The audio is never stored, only a line describing it: length, size, how it was sent, the languages heard and the
cost, for example `[voice note, 4 s, 11.2 KB, sent as 16 kHz PCM; heard as hi-IN then en-IN; about $0.000667 at list
price ($0.0001667 a second); the audio is not kept]`. Its request reads `GET wss://transcribestreaming.ap-south-1…`.
With Voxtral the model is `bedrock-oss:mistral.voxtral-small-24b-2507` and the row holds the instruction and the
tokens instead (Voxtral's price is not in the desk's tables). The answer is the agent's own row, as for a typed
question. Each spoken reply is a row too (agent `voice-speak`, model `polly:Kajal/neural`) with the text spoken and
its characters priced at Polly's neural list price, $16 per million characters (a list price; AWS bills per its own
page).

**The permissions.** Writing voice notes down needs the server's role (`openfno-ec2-bedrock`) to allow Amazon
Transcribe streaming over a WebSocket in Mumbai ([Speech-to-text](#speech-to-text-amazon-transcribe)). Spoken replies
need it to allow Polly. Add this statement to its policy:

```json
{"Effect":"Allow","Action":"polly:SynthesizeSpeech","Resource":"*"}
```

Until then Polly answers 403. That is not a desk incident: the answer stays text, the owner is told once (per API
start) what is missing on Telegram and by a 503 in words on the console, Polly is not asked again for an hour (from
either), the row is `refused`, not `failed`, and the log line is Information. Once the permission is added, spoken
replies start within the hour, with no deploy. (Added 11 Oct 2026: Polly now speaks from the server.)

**Nothing calls AWS by itself.** No test, CI job, health probe or startup check reaches Bedrock, Transcribe, Polly or
Telegram: the tests (`AiVoiceTests`) decode voice notes they make with Concentus's own encoder, and answer from a
scripted Transcribe stream (`TranscribeTestKit`), a scripted Mantle, a scripted Polly and a scripted bot; the real
signer is tried only with made-up credentials, sending nothing. The console's endpoints are tested the same way, on
WAV recordings made in the test; the browser's WAV encoder and voice client are tested in `web/src/lib/wav.test.ts`
and `voice.test.ts`. Hands-free's wake matcher, budget and endpoints are tested in `AiVoiceHandsFreeTests` (on WAV made
in the test, a scripted Bedrock and a scripted Transcribe), and its voice-activity detector on synthetic speech, coughs
and fans in `web/src/lib/vad.test.ts`. The Transcribe client is tested in `AmazonTranscribeClientTests`, the framing in
`AwsEventStreamTests` and the PCM conversion in `PcmAudioTests` ([Speech-to-text](#speech-to-text-amazon-transcribe)).

### Speech-to-text: Amazon Transcribe

**What changed, and why (22 Oct 2026).** Voxtral Small on Bedrock's OpenAI-compatible (Mantle) endpoint wrote the
voice notes down from 11 Oct. From about mid-October Mantle answered every one with a 400, "Model does not support
audio modality", with the audio part first or second, and AWS marked the model Legacy; its model card now lists speech
input under the Converse API only. Converse (`bedrock-runtime`) is not open to the desk's AWS account yet ("Operation
not allowed"). So no voice note or recording could be heard. Amazon Transcribe streaming replaces it as
the default (`Ai:Voice:TranscribeProvider` = `transcribe`); Voxtral stays behind `voxtral` for the day Bedrock takes its
audio again (`AI_VOICE_TRANSCRIBE_PROVIDER=voxtral` in `.env`, then the settings are generated again and the API
restarted). Nothing after the transcript changed: the wake check, the agent prefix, the prompt line, the answer and
Polly are the same for either.

**How one recording is streamed** (`AmazonTranscribeClient`, written to AWS's guide, mirroring the IRA project's Python
client):

1. The sound as 16 kHz mono signed 16-bit little-endian PCM (`PcmAudio`).
2. A presigned URL, valid 5 minutes (`X-Amz-Expires=300`, AWS's most), signed by AWSSDK.Core with the instance role's
   credentials (IMDSv2), its session token signed in, `host` the one signed header:
   `wss://transcribestreaming.ap-south-1.amazonaws.com:8443/stream-transcription-websocket?media-encoding=pcm&sample-rate=16000&identify-multiple-languages=true&language-options=hi-IN,en-IN`
   plus the `X-Amz-*` parameters. The signature is checked in a test against the guide's own steps, computed by hand.
3. The sound in AWS event-stream frames (prelude, prelude CRC32, headers `:message-type=event`,
   `:event-type=AudioEvent`, `:content-type=application/octet-stream`, payload, message CRC32), 3,200 bytes (100 ms)
   each, sent at up to eight times real time; then an empty `AudioEvent` ends the stream.
4. Transcribe's `TranscriptEvent` frames are read as they come; partial results are dropped and the final ones joined
   in order. The stream ends when Transcribe closes it, or 5 s after the last frame with nothing more from it. The
   whole stream may take 30 s plus the sound's own length.
5. An exception frame (`:message-type=exception`, `:exception-type` BadRequestException, LimitExceededException,
   ServiceUnavailableException, InternalFailureException, ConflictException …) fails the call in words, as the other
   providers' refusals read: `http 400: Amazon Transcribe refused the stream: …`, `http 429: Amazon Transcribe's limit
   was reached …`. A refused upgrade (403) names the permission and the region. A timeout says so. The call's row is
   `failed` with that reason; the log line is Information.

**Languages.** `identify-multiple-languages` over `hi-IN` and `en-IN`: Transcribe identifies the language as it is
spoken and may switch inside one recording, as Hinglish does; multi-language identification takes PCM only, which is
why the voice note's own Ogg/Opus is never sent. `preferred-language=hi-IN` is sent only with
`TranscribeIdentifyMultiple` off (`identify-language`, one language for the recording): the `StartStreamTranscription`
reference allows it with `identify-language` alone, although the developer guide's example shows it with both. Hindi
comes back in Devanagari and English in Latin letters, so a mixed note reads "इरा, आज का P&L kya hai?". Transcribe
needs about a second of speech to identify a language; it takes no instruction, so the desk's strategy names are not
hinted (a custom vocabulary would be an AWS resource of its own, not made).

**Sources.** AWS's developer guide, "Setting up a streaming transcription"
(<https://docs.aws.amazon.com/transcribe/latest/dg/streaming-setting-up.html>: the WebSocket URL, its signing, the
event-stream encoding and the exception headers), "Language identification with streaming transcriptions"
(<https://docs.aws.amazon.com/transcribe/latest/dg/lang-id-stream.html>), the `StartStreamTranscription` API reference
(<https://docs.aws.amazon.com/transcribe/latest/APIReference/API_streaming_StartStreamTranscription.html>), the
supported-languages table (both `hi-IN` and `en-IN` stream) and AWS's price list for `ap-south-1`: standard streaming
at $0.0001667 a second ($0.01 a minute, published 11 Sep 2026), billed by the second with no minimum; language
identification costs nothing more.

**The permission.** The role needs `transcribe:StartStreamTranscriptionWebSocket` (the WebSocket API's own action;
`transcribe:StartStreamTranscription` is the HTTP/2 one) in `ap-south-1`. The owner added both on 22 Oct 2026, limited
by `aws:RequestedRegion`, in a statement to this effect:

```json
{
  "Effect": "Allow",
  "Action": ["transcribe:StartStreamTranscription", "transcribe:StartStreamTranscriptionWebSocket"],
  "Resource": "*",
  "Condition": {"StringEquals": {"aws:RequestedRegion": "ap-south-1"}}
}
```

Without it the upgrade is refused with a 403, which the owner sees as "I could not make out that voice note: http 403:
Amazon Transcribe refused the stream: the server's AWS role needs transcribe:StartStreamTranscriptionWebSocket in
ap-south-1, or its signature was refused (call #…)".

**Not yet measured.** How well Transcribe hears the owner's Hinglish, the desk's strategy names and NIFTY strikes has
not been measured on real notes yet; the Calls tab keeps each transcript beside its audio's length for that.

### Ira speaks first

Step 3a (11 Oct 2026): when something matters, Ira does not wait to be asked. Each alert is one short message in the
private chat of every linked owner (the Telegram assistant's owners), followed by the same words as a Polly voice note.
Code writes every word from the desk's own records (`IraDesk`, `IraAlertText`). No model is asked, so every number is
the desk's.

**What is told.**

| Event | Told when | Example |
| --- | --- | --- |
| The AI Trader acted live | An `ai_trader_decisions` row in `live` mode, not in a replay, with `Executed`: a buy, an exit, a strategy started or stopped. A buy or start waiting for the Validator and the Risk Memo is told once it is placed. Shadow and replay decisions, refusals and "none" are never told. Its reason is its own stored words, cut to the first sentence and 140 characters. | "The AI Trader bought 2 lots of NIFTY 25100 CE at ₹120.50, with a stop at ₹95 and a target at ₹170. Its reason: NIFTY broke above the morning high with call OI building." |
| Risk rules stopped a run | A live run's `RUN_STOPPED` signal signed `risk-guard`: its overall stop loss, trailing stop or target ([the stop pipeline](strategies_module.md)). Recaps, backtests and replays are not told. The net is the run's after charges (`RunPnl`, as the run page shows it). | "Risk rules stopped Ghost Tangent Crossings on NIFTY in admin's account: its overall stop loss was hit. The run ended ₹5,068 down after charges." |
| Risk rules closed a group | A live run's `CLOSE_GROUP` signed `risk-guard` whose reason is a group rule's. A leg's own stop is not told. | "Risk rules closed group G1 of Fulcrum on BANKNIFTY in coderforchange's account: its group target was hit. The run is ₹1,240 up after charges so far." |
| A Sentinel incident | An incident at `high` or `critical` when Ira first sees it: its title and the first line of its summary. One that opens at medium and rises later is not told. A reopened one keeps its row and is not told again. | "Sentinel opened a critical incident: Dhan feed silent. No tick for 5 minutes since 10:52 IST." |
| A circular applies | A `compliance_follow_ups` row with an alert ([the Compliance Triage's alert](#compliance-triage)), once per circular: its source, title and the dates it takes effect. A row made by Mark handled before any alert is not told. | "A SEBI circular applies to the desk: Review of certain aspects of the Closing Auction Session, market timings and settlement methodology for derivatives contracts. It takes effect on 7 December 2026 and 8 February 2027. What changes is on the Desk System channel." |
| Big market news | Any hour of any day (owner, 16 Nov 2026). An `ok` [Market Impact](#market-impact-analyst) record rated `NewsMinImpact` (2) or more, not a repeat of a story already told, about a headline first seen within `NewsMaxAgeMinutes` (60). In Hinglish. NIFTY's and MCX crude's change on the day are added only while their quotes are under 15 minutes old. A failed try that may still be retried holds the mark; an invalid record is never told. `Ai:Voice:Alerts:News` false stops these alone. **The news channel:** once a linked owner sets one with `/newschannel <id>`, every news alert goes there (text and voice), not to the owners' chats and outside their hourly cap. The bot must be the channel's admin; the channel is set only after the bot's hello post there went through. A channel post forwarded to the bot answers with the channel's id; `/newschannel off` sends the news back to the owners (`IraNewsChannel`, `ai.voice.alerts.newsChannel`). | "Bahut badi khabar, asar 3/3 (Reuters, 10:05 IST): Iran ne peace talks ka ishaara diya, Brent $6 gira. NIFTY pe asar: upar, din zyaada hil sakta hai. Abhi aaj: NIFTY +0.62%, crude -3.10%. Kyon: … Dekhna: …" |

The other wordings: "The AI Trader exited 2 lots of NIFTY 25100 CE at ₹88.50. Its reason: …", "The AI Trader started
Ghost Tangent Crossings on BANKNIFTY with 1 lot, run 512. Its reason: …", "The AI Trader stopped run 512, Ghost Tangent
Crossings on BANKNIFTY, and squared off 2 positions. Its reason: …".

**The two briefings**, on NSE trading days only (the exchange calendar through `IMarketSessionService`: never on a
weekend or a holiday). Neither counts toward the hourly cap.

- **Morning, `MorningAt` (09:10 IST).** The Macro Analyst's band and size, the Technical Analyst's grade per index, and
  the Options Analyst's stance per index: the latest `ok` report of the day written by then, as the AI Trader's brief
  reads them (`DeskAnalysts.LatestOkAsync`). Then the runs the morning plan started per account (`DeskPlanBuilder`, the
  Desk's own count). What is missing is said plainly. "Good morning. Macro: lean bullish, size 0.80. Technical: NIFTY
  bullish B, BANKNIFTY neutral C; SENSEX not graded. Options: NIFTY range-bound, BANKNIFTY bearish, SENSEX neutral.
  Morning plan: 1 of 3 runs started for admin, 0 of 2 for coderforchange." With nothing written yet: "No Macro report
  yet today." and so on. Then, when the US stocks recorder has a US session that closed after NSE's last close, the
  night in brief: "US overnight: INDY -0.5% vs NIFTY 50 -0.3%, SPY +0.1%, QQQ +0.9%." (the Indian ADRs first, once Dhan
  lists them; [Dhan connector](dhan_connector.md#us-stocks-at-night-global-stocks-live-feed)). Last, when the Dhan news
  recorder stored anything since the last NSE close, one sentence on it: "Overnight news on F&O stocks and indices
  (Dhan): 12, 3 negative (RELIANCE, INFY, SBIN)." ([Dhan connector](dhan_connector.md#news-and-market-movers)). Both come
  after the plan, so a long briefing loses them before it.
- **Close, `CloseAt` (15:40 IST).** On a day whose session closes later, ten minutes after that close. Each account's
  day net after charges, the best and the worst run, and the AI Trader's day, through the same calls Today makes
  (`TodayBuilder.TradingAsync` and `AiTraderAsync`), so the two never differ. "The market has closed. Day net after
  charges: admin ₹81,804 down, coderforchange ₹1,200 up. Best run: Ghost on NIFTY for admin, ₹5,000 up. Worst run:
  Fulcrum on BANKNIFTY for admin, ₹86,804 down. The AI Trader acted twice; its book is ₹1,240 up after charges." The AI
  Trader's part may also be "made no trade", "in shadow mode, made 3 paper trades, …" or "was off".
- A briefing missed by more than 30 minutes (the API down at its time) is not sent late.

**How it runs.** `IraAlertService`, a hosted service, makes one pass a minute, starting 90 s after a start, as the
scheduled agents do. It runs only where they run (`Ai:SchedulerEnabled`), while `Ai:Voice:Alerts:Enabled` is on and
the bot has its token. It asks no model.

**The high-water mark.** One `system_settings` row, `ai.voice.alerts.marks`, keeps a cursor for each source
(decisions, run signals, incidents):
- `through`: every row at or below it is dealt with;
- `told`: the rows above it already told;
- `seen`: the newest row the last pass saw.

A pass reads only the rows after `through`. It moves `through` to the previous pass's `seen`, so a row whose insert was
still committing while a newer one was read is never stepped over. It never moves past a buy or start still waiting
for its checks. The row also keeps the day each briefing last went and each owner's sends in the last hour.

- **Nothing twice.** The row is saved before anything is sent. A crash between the two loses a message rather than
  sending one twice.
- **Nothing missed across a restart.** The marks carry on where they were. Anything first seen more than 30 minutes
  before the pass is passed over, not told: after a restart Ira tells the last half hour, never older history.
- **The very first pass** starts the marks at the newest rows, so nothing already in the tables is told.

**Not too much.** At most `MaxPerHour` (8) event messages go to one owner in a rolling hour. Past that, events fold,
and the next message he gets ends with "And 3 more alerts since 10:59 IST: see Today on the console." That message is
the next event, the next briefing, or, once the hour has room again, the line on its own.

**`/alerts`.** `/alerts off` stops the events and the briefings for that owner only; `/alerts on` brings them back;
`/alerts` alone says where they stand. Each owner's choice is kept in `system_settings` as
`ai.voice.alerts.owner.<Telegram user id>` (`on` or `off`), and is on until he turns it off. Only the command writes
it. While the desk-wide switch is off, `/alerts` says so.

**Voice.** The text goes first. The same words then go through the assistant's one voice (`AiVoiceService`, Polly's
Kajal), once per distinct message, and reach each owner as a voice note. Each is a `voice-speak` row with source
`alert`, which the Calls tab shows as "Ira alert". The voice's one-hour back-off after a Polly refusal applies here
too. If Polly cannot speak, the text has already gone. A message is kept under 350 characters, cut after its last
whole sentence, so it is about 25 seconds aloud.

**Quiet.** Each alert sent is logged at Information ("Ira: told upendra (risk, text and voice): …"). Every failure is
logged at Information too, so Sentinel never raises an incident for an alert. Nothing changes in the trades and system
channels, the AI daily digest, or what the AI Trader does.

| `Ai:Voice:Alerts` | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | The desk-wide switch: off, Ira tells nobody anything first |
| `MorningAt` | `09:10` | The morning briefing, IST, on NSE trading days |
| `CloseAt` | `15:40` | The close briefing, IST; ten minutes after a later close |
| `MaxPerHour` | `8` | Event messages per owner per hour; briefings are not counted |

**Tests** (`IraAlertTests`, no AWS and no Telegram: a scripted Polly and a scripted bot): the exact words of each event
and briefing; shadow, replay, refused and older decisions, recaps, backtests and a leg's own stop told nothing; a buy
waiting for its checks told once placed; the mark across a restart, with history older than 30 minutes passed over;
the cap's "and N more"; `/alerts off` for one owner only; no briefing on a weekend or a holiday; Polly refusing with the
text still sent.

## Actions (with a PIN)

Step 4 (12 Oct 2026): Ira does things, but only after the owner confirms with his PIN. The model only **proposes**;
**code** checks the proposal, resolves its exact target, waits for the PIN, and carries it out as the owner, through the
same services and checks as his own click. Paper desk only: no broker is ever called.

| Action | Proposal tool | Carried out by (the console button's own path) | Checks it meets |
| --- | --- | --- | --- |
| Stop a strategy run | `propose_stop_run`: by `run_id`, or by strategy, underlying and account when exactly one live run matches | `StrategyRunControl.StopAsync` (runner stopped, every leg squared off, `RUN_STOPPED` by "upendra via Ira"); `StopOrphanAsync` for a row left open with no runner; the run-stopped notification | The strategies module grant; still running when confirmed |
| Start a strategy run | `propose_start_run`: strategy, underlying, lots (1 to 50), account (the owner's own by default) | `StrategyStartService.StartAsync`, the Start button's service; the run's "started by" is "upendra via Ira" | Every check the Start button meets: the market's hours, a duplicate or open row, the run cap, the host's memory, the account's package; the strategies module grant |
| Square off | `propose_square_off`: one manual-book position (`position_id` or `symbol`), or all open ones of an account (`all`) | `IPaperTradingService.ClosePositionsAsync` on the manual book, the reduce-only close the book's square-off and the risk guard use | Only the positions the owner was shown, and only those still open; the strategies module grant |
| Switch an AI agent | `propose_agent_switch`: agent and on or off; switching `ai-trader` off pauses the AI Trader | `AiSettingsStore.SetAgentEnabledAsync`, AI → Agents' own switch, with "upendra via Ira" as who and the reason | Built; not already in that state; never the Desk Assistant itself |
| Close an account (12 Oct) | `propose_close_account`: the account (`admin`, `coderforchange`, "my account") | Every live run through the single stop's path above, and the manual book's open positions through the square-off's close, together on one PIN (`IraAccountCloser`, [below](#closing-an-account)) | What is still open at the PIN; the strategies module grant on each item |

Nothing else: no broker order, deploy, setting or risk-limit change, delete or user change. (`ManualOrderService` places
orders; it does not square any off, so a square-off takes the book's own close instead.)

**Who is offered them.** The five tools are offered only to the Desk Assistant, only in a console or Telegram chat, and
only when the asker is an active admin as his account row says now (`AiCatalog.ActionsOffered`, checked by the gateway
on every call). Its prompt then gets `AiCatalog.ActionsPrompt`: what it may propose, that a proposal does nothing by
itself, never to ask for or repeat a PIN, and never to say an action is done. Every other agent, a script's `POST ask`,
a scheduled call and a trader read only, and their limits say so. `Ai:Actions:Enabled` (default true; `.env`
`AI_ACTIONS_ENABLED=false`) switches the whole thing off: no tool is offered, and an action already waiting is refused.

**A proposal** (`IraActionResolver`) validates and resolves its target in code: the exact run, account, positions or
agent. Anything ambiguous or wrong is an error the model reads and relays, and nothing is stored:

- "Two live Ghost Tangent Crossings runs on NIFTY: run 512 (upendra) and run 530 (coderforchange). Which one? Give its
  run_id."
- "Run 550 is upendra's manual book, which is never stopped: square off its positions with propose_square_off instead."
- "Position 90 is not in upendra's manual book (it belongs to run 512): a strategy run's legs are squared off by
  stopping the run."
- "The News Analyst is already off: nothing to change."
- Without a PIN: "Set a PIN first: /pin 1234 on Telegram or the Action PIN box on AI → Assistant."

A valid one is stored as a pending row of `ai_actions` (`IraActions`): the owner's console user, the channel, the
conversation (and the Telegram chat), the model call that proposed it, the kind, the resolved target as JSON, the
sentence code wrote, and when it expires (`Ai:Actions:ConfirmSeconds`, 120). A newer proposal in the same conversation
replaces an older one still waiting (`Replaced by action #13.`), so only the newest can be confirmed. The tool's answer
tells the model the summary and how the owner confirms; it adds "Nothing has happened yet."

A PIN confirms only an action the owner was shown. The console and the Ira app confirm by the number on the card they
show, which carries the action's own summary. On Telegram the bot confirms only the action whose "Type your PIN"
message Telegram took for that chat (review of 2 Nov 2026: a follow-up's proposal replaced the shown action and then
every model failed, so the PIN typed for #12 ran an unseen #13).

**Confirming.** The right PIN moves the row from pending to confirmed exactly once, under one gate, so a double confirm
(two clicks, two tabs) carries it out once; the second is told "Action #12 is already being carried out." Then code
carries it out and records `executed` or `failed`, with the time and the result. A wrong PIN is refused ("Wrong PIN: 2
tries left before actions lock for 15 minutes. Nothing was done."); three wrong PINs within 10 minutes lock the owner's
actions for 15 minutes, logged at Information ("upendra's actions are locked until 10:45 IST after 3 wrong PINs"), and
proposals are refused while locked. The lock is kept in the API's memory, as the AI rate limit is: an API restart
lifts it. An action not confirmed in time is refused, and its row is marked expired when it is next touched (a PIN, a
cancel, a newer proposal in its conversation); nothing sweeps the table. An action is confirmed only on the channel it
was proposed on, by the admin it was proposed for.

**On Telegram.**

1. The owner: "Stop the Ghost run on NIFTY in my account."
2. The answer, then the bot's own message: "Action #12: Stop run 512 (Ghost Tangent Crossings on NIFTY, upendra's
   account) and square off its open positions, as the Stop button does. It waits until 11:44 IST. Type your PIN to
   confirm, or /cancel."
3. The owner types the PIN. The bot deletes that message first (`deleteMessage`; a bot may delete what it was sent in a
   private chat), checks it, carries the action out and replies: "Done: run 512 (Ghost Tangent Crossings, NIFTY,
   upendra) stopped at 11:42 IST, 2 positions squared off; net −₹1,240 after charges." The outcome is added to the
   conversation, so "and now?" is answered knowing it.

A typed message of 4 to 8 digits is always handled there, before any model: with nothing waiting it is still deleted
("No action is waiting for a PIN. I deleted your message."), so a PIN typed late never reaches a model or `ai_calls`.

The bot remembers, per chat and in memory, the action whose PIN request Telegram took. An action the owner was never
shown is cancelled (its `Error` starts "Never shown: ") and he is told that nothing waits:
- an answer that fails after proposing one: "No model answered (call #…): … Nothing is waiting for your PIN.
  Action #13 (…) was proposed during this answer but never shown to you, so I cancelled it. It replaced action #12
  (…), which will not run either. Ask again if you still want it." The replaced action is not brought back;
- a proposal tool that failed after storing its action, or a PIN request Telegram refused;
- a PIN that meets a waiting action the bot never offered (an API restart in between, a crash): "Nothing was done.
  Action #13 (…) was proposed, but its PIN request never reached you, so a PIN cannot confirm it: I cancelled it." The
  PIN is not checked, so it counts toward no lock.

A newer proposal that was shown says what it replaced on the line above its PIN request: "Action #12 is replaced by
this one and will not run."
A voice note is never a PIN: its transcript is asked as a question, as any heard words are. `/cancel` drops the action
waiting ("Cancelled action #12: nothing was done."). `/pin 1234` sets the PIN when none is set; `/pin <old> <new>`
changes it, and a wrong old PIN counts toward the lock; `/pin` alone says whether one is set. Every `/pin` message is
deleted.

**On the console** (AI → Assistant). An answer that proposed an action ends in a confirm card: what it does and its
number, the sentence code wrote, a countdown, a PIN field (`type=password`, `inputmode=numeric`,
`autocomplete=one-time-code`), Confirm and Cancel. The newest card takes the keyboard. The PIN goes to
`POST api/Ai/actions/{id}/confirm` and nowhere else: never into the conversation. The card then says "Done: …" or
"Not done: …", or the wrong-PIN, lock, expiry or cancel line. The side panel's **Action PIN** box sets or resets the
signed-in admin's PIN (twice, to be sure): signed in already, the console needs no old PIN. The tool step reads
"Propose", not "Read".

### Closing an account

The owner, 12 Oct 2026: "If I tell Ira to close all trades of a particular account, everything should close together."
`propose_close_account(account)` closes everything open in one account on one PIN.

**Which account.** The owner's own ("my account", "mine", "me", or his user name) or one he manages: every account
but a service one, as the Desk lists them for an admin. Case, spaces, an "@" and a trailing "'s account" are ignored
("Admin's account", "@coderforchange"); an exact user name wins, else a distinctive part (3 letters or more) of an
active account's name. Two matches are an error ("Two accounts match code: coder-x, coderforchange. Which one?"), and
so is none ("There is no account named mallory. The accounts: …").

**The proposal** (`IraActionResolver.CloseAccountAsync`) lists, in code, what is open now:

- every live strategy run of the account, Running or Stopping (not a recap or a replay, not the pattern-alerts
  runner), with its strategy, underlying, open legs and net after charges (`RunPnl`, as its card shows it);
- every open position of its manual book, with its contract (the instrument master's label, as the console's), side,
  lots and unrealized P&L marked at the latest quote (the stored mark where none is known).

Nothing open is an error the model reads: "Nothing is open in admin's account." The summary names at most six runs and
six positions, then "and N more"; the action's parameters keep every one of them, and the tool's answer carries the
full list for the console's card (up to 80 items, about 105 characters each, under `Ai:MaxToolResultChars`):

> Close everything in admin's account: stop 7 runs (Ghost Tangent Crossings NIFTY run 512, Fulcrum BANKNIFTY run 530,
> Ghost Tangent Crossings SENSEX run 541, Smc Structure Break NIFTY run 544, Fulcrum NIFTY run 547, Ghost Tangent
> Crossings BANKNIFTY run 551 and 1 more) and square off their 9 open positions, and square off 3 manual positions
> (NIFTY 25100 CE · 27 Oct ×2, NIFTY 25000 PE · 27 Oct ×1 and BANKNIFTY 56000 CE · 27 Oct ×1). Net now: runs −₹12,351
> after charges, manual positions −₹600 unrealized.

The two figures are kept apart on purpose: a run's net is after its charges, a manual position's unrealized P&L is
before them.

**One PIN closes it all** (`IraAccountCloser`). At the PIN, code reads again what is still open; whatever closed after
the proposal is skipped and reported, not stopped again. Then, at the same time:

- each run still open is stopped through `IIraActionHands.StopRunAsync`, the single stop's own path
  (`StrategyRunControl.StopAsync` squaring off its legs, `StopOrphanAsync` for a run with no runner, the run-stopped
  notification);
- the manual positions still open are squared off together through `SquareOffAsync`, the book's reduce-only close.

At most **four** items run at once (`IraAccountCloser.Parallelism`, `Parallel.ForEachAsync` with
`MaxDegreeOfParallelism = 4`): the server has two CPUs and was overloaded on the day this was asked for, and a stop is a
runner process to end plus a square-off to fill. Each item resolves its hands in a DI scope of its own, so no two stops
share a database context. Every item ends on its own: one that is refused or throws is reported as failed, and the
others go on. A run the desk finds already stopped (`IraOutcome.Gone`) counts as closed already, not failed.

**The reply** is one message, with the account's day net after charges as the Today page states it (its live runs
started today, recaps left out). What the manual positions realized is said apart, since Today counts runs:

> Done: admin's account closed at 12:41 IST: 7 runs stopped, 6 strategy positions and 3 manual positions squared off
> (the manual ones realized −₹560 before charges). Day net −₹12,880 after charges.

> Partly done: admin's account at 12:41 IST: 5 runs stopped, 6 strategy positions and 3 manual positions squared off
> (the manual ones realized −₹560 before charges); 1 failed: run 530 (the runner did not stop in 30 s); 1 had closed
> already: run 553. Day net −₹12,880 after charges.

"Done" only when nothing failed; with a failure the action is recorded `failed` (only part was done) and the reply says
"Partly done", never "closed". With nothing left to close: "Not done: everything in admin's account had closed already
(run 512, run 540): nothing was left to close."

**On the console** the card lists everything to close in a scrolling list with the count ("10 to close in admin's
account: 7 runs (9 open legs) · 3 manual positions"): each run with its open legs and net, each manual position with
its side, lots and unrealized P&L. A partial close shows a "partly done" badge. **On Telegram** the bot sends the
summary, capped as above, and the one reply.

**The PIN** is per console user, 4 to 8 digits, and kept only as a salted PBKDF2-SHA256 hash (600,000 iterations) in
`system_settings` under `ai.actions.pin.<user id>`. It is never stored or logged in clear: not in `ai_calls` (a typed
PIN is handled before the gateway), not in the activity log, not in the API's log, and the console never puts it in a
question.

**The activity log.** Every outcome is a row of the desk's activity log (System → Log), written as the middleware
writes one for a request, with the actor "upendra via Ira": method `IRA`, path `ira/actions/<id>/<outcome>`, action
`ira-<kind>-<outcome>` (for example `ira-stop-run-executed`), module `strategies` (or `ai` for a switch), the target
(the run, the book, the agent) and a sentence with the summary and the result. Outcomes: `executed` (200), `failed`
(409), `cancelled`, `expired` (410), `wrong-pin` (403), `locked` (423); setting or changing the PIN is a row too
(`ira-pin-set-set`, `ira-pin-set-changed`). An account close writes one row per item before the action's own
(`ira-close-account-executed` or `-failed`, target the account): `ira-close-account-run-done` (200),
`…-run-already-closed` (410), `…-run-failed` (409) and the same for `position`, path
`ira/actions/<id>/<run|position>/<id>`, with a sentence ("Closing admin's account (action #12) via Ira (console): run
512 (Ghost Tangent Crossings on NIFTY) stopped, 2 positions squared off; net −₹1,240 after charges."). The console's
confirm and cancel requests also have the middleware's own row ("Ira's action #12: executed.").

**Tests** (fakes only: no broker, no AWS, no Telegram): `IraActionsTests` (each proposal resolves its target; two
matching runs are an error naming both; no PIN, a trader, a script or another agent proposes nothing; a wrong PIN is
refused and three lock; an expired action is refused; the right PIN carries it out once, and two confirms at once
carry it out once; a refusal by the desk is a failed action; switched off, nothing runs; every outcome is in the
activity log; the PIN is only a salted hash), `IraActionsWiringTests` (only the Desk Assistant in an admin's chat is
offered the tools, and not with `Ai:Actions:Enabled` off; the console endpoints behind the admin policy, over HTTP; on
Telegram the typed PIN is deleted, checked and carried out without a model, three wrong PINs lock, `/cancel`, a late or
stray PIN, `/pin`; a PIN never confirms an action whose PIN request did not reach the chat, the 2 Nov review's probe
among them; a shown replacement says what it replaced and only it runs; a shown action that expired runs nothing),
`IraCloseAccountTests` (the proposal lists runs and positions, recaps and the alerts runner left out; nothing open is
an error; the account named tolerantly, an ambiguous one refused; one PIN closes everything; what
closed before the PIN is skipped; one failure does not stop the others; four at a time and never more; a row per item
and one for the action; a trader, a script or another agent proposes nothing), `IraDeskHandsTests` (the start through
`StrategyStartService`'s checks with real runner processes; the stop's path; an account close stopping real runners
and an orphaned row together, each in its own scope, leaving another account's run alone; the square-off; the switch)
and `AiVoiceTests` (a heard number is a question, never a PIN); the console's in `web/src/lib/aiActions.test.ts`.

## Talking to the agents

The owner can question every built agent, not only the Desk Assistant (owner, 3 Oct): to test it, and to correct it.
Asked with their task prompts, the scheduled agents answered in JSON or not at all: each prompt demands one JSON
object, and most give no tools.

**As itself.** A question from the console or Telegram (source `console` or `telegram`, `AiCatalog.ChatSources`) to an
agent with a chat persona (`AiAgentDef.ChatPrompt`) gets that persona and its chat tools (`ChatTools`) instead. The
persona says:
- who it is and what its scheduled job is;
- what it can read in a chat, tool by tool;
- to explain its own past work from those records, never invent a decision, a number or a reason, and say plainly when
  the records do not show something;
- that it cannot save anything: a correction is kept as its memory with 👎 and the right answer under its reply, or
  as a note with `/remember`.

Its scheduled work (sources `schedule`, `check`, `preview`, and `dry-run` for a rehearsal of the AI Trader's checks,
[AI Trader](ai_trader.md#a-dry-run-of-the-checks)) keeps its task prompt and tools, and so does a script's
`POST ask` (source `api`). The Desk Assistant has no separate persona: its prompt already is one. A switched-off agent
cannot be asked (409), as the Desk Assistant cannot.

| Agent | Reads in a chat |
|---|---|
| AI Trader | `get_ai_trader_decisions`: a day's looks (that day's replays too, each marked), a replay's, or the latest; what it proposed, its reason, the verdict and the rule; the day's totals. `get_ai_trader_decision`: one look with the brief it read, its plan and result, the memories its call was given (with their status now) and the shadow position it opened. `get_ai_trader_book`, `get_ai_trader_scoreboard` and `get_ai_trader_lessons`, through the same builders as its panel; the lessons with what its next look reads (`readNow`). `ai_trader_look_now` (below). |
| Trade Reviewer | `get_trade_reviews`: a day's, a run's or the last days' reviews, by verdict, with the run's strategy and account, and the totals by verdict. `get_trade_review`: one in full (journal, deviations, stale fills, the lesson, a second review's verdict). And the tools its reviews use: `get_runs`, `get_run`, `get_strategy_spec`, `get_quotes`, `get_option_chain_summary`. |
| News Analyst | `get_news_events`: its records by the items' publication time (default the last 24 hours), by direction, event or symbol, with the items in the window it has not read yet counted. `get_news_event`: one record with the item and the exact text it read (`NewsAnalystAgent.HeadlineText`, `FilingText`). `get_news`: the items themselves. |
| Incident Explainer | `get_incidents`; `get_incident`: one incident with every evidence line, masked, and its explanation; `get_incident_explanations`: its explanations of the last days beside their incidents. And `get_latest_checkup`, `get_runs`, `get_open_positions`, `get_quotes`. |
| Technical Analyst | `get_analyst_reports`: its reports of a day (default today) or the last days, by status, each with what it concluded (bias, grade, key levels per index) and the day's totals; `analyst` defaults to the analyst asking. `get_analyst_report`: one report in full, with the facts the code handed it. And `get_quotes`, `get_open_positions`. |
| Options/OI Analyst | `get_analyst_reports`, `get_analyst_report` (each index's stance and lines; the chain facts it was handed). And `get_option_chain_summary`, `get_quotes`: these answer for now, not for a past report. |
| Macro Analyst | `get_analyst_reports`, `get_analyst_report` (the band, the clamped size, the facts it rested on and every fact it was handed). And `get_quotes`, `get_forecasts`, `get_news`. |
| Fundamental Analyst | `get_analyst_reports` (a stock's with `symbol`), `get_analyst_report` (the metrics with their quotes, and the filing's text exactly as handed over). And `get_news`. |
| Validator, Risk Memo, Execution Reporter | `get_ai_trader_checks`: the three's records for an IST day, or on one decision (its verdict, its memo and the notes on the fills it made), by agent, with each record's structured part. And `get_ai_trader_decisions`, `get_ai_trader_decision`: the decisions they were about, with what was placed. |
| Data Curator | `get_data_checks`: its passes of the last days with their high findings, or one in full (every finding's facts, readers, severity, impact and fix, and what was checked). And `get_incidents`, `get_latest_checkup`, `search_docs`. |
| Compliance Triage | `get_circulars`: the recorded circulars by source and by its verdict (yes, no, unclear, untriaged), or one with the text read from its document, its quote and what would change. And `search_docs`. |
| Strategy Researcher | `get_research_notes`: its weekly notes with their ideas, or one week with the backtests, paper results and checks it read. And `get_strategy_history`, `get_strategy_spec`, `search_docs`. |

Every chat tool only reads and is projected field by field, its free text masked like the desk tools'
(`AiAgentChatToolTests`). A call runs only the tools it offered: a model that names another agent's tool is told the
ones it has.

**What the AI Trader would do now** (`ai_trader_look_now`, `AiTraderAgent.PreviewAsync`):

| Step | Rule |
|---|---|
| Built | As a live look: the brief as of now (`MarketBriefBuilder`), the stop floors, its book (its account in live mode, else today's shadow book) and its last looks of the day |
| Asked | Its own decision prompt once, with the memories a look now reads (`AiTraderMemory`: lessons from earlier days, notes and corrections written before), not counted as used |
| Judged | `AiTraderGuard`, on the book as it is once the answer is in |
| Saves | Nothing: no `ai_trader_decisions` row, no shadow position, nothing placed. Its scoreboard, its lessons' tests and its next look never see it. The model call is a row on the Calls tab (agent `ai-trader`, source `preview`) |
| Who pays | The asker: the call is made in his name, so his rate limits count it (two in flight, 30 in ten minutes), never the AI Trader's own looks |
| Never | While a market replay it decides in is playing: it says so, and no model is asked |
| Time | Up to 3 minutes, the tool's own limit (`IAiTool.Timeout`); the other tools keep 30 s |
| Answers | Each section of the brief shortened to its first lines, the plan and its reason, the contract, the verdict and the rule, the memories it read |

**Memory in a chat.** Each agent reads its own memories, as any call does, and a correction or a `/remember` note in
its chat becomes its memory (owner, 1 Oct: "a correction on any agent's work becomes its memory"), read in its
scheduled work too. The AI Trader's chat is given what its next look reads: a lesson only once the day it was learned
from is over (`AiMemoryBook`), never one reflected from today's own session. A past decision it explains read only the
memories its record lists.

**On the console** (AI → Assistant):
- A picker above the conversation: Desk Assistant (the default), AI Trader, Trade Reviewer, News Analyst, Incident
  Explainer, Technical Analyst, Options Analyst, Macro Analyst, Fundamental Analyst, Data Curator, Compliance Triage, Strategy Researcher, and from 10 Oct the Validator, the Risk Memo and the Execution Reporter (those three console only, no Telegram prefix). The choice survives a reload; `/ai/assistant?agent=ai-trader` opens one, and each agent's panel on AI →
  Agents links to it ("Talk with it").
- One conversation per agent while the page is open: switching back finds it as it was, and an answer streams on in
  its own conversation. One question at a time across them.
- The header says what the agent does, when it runs, and what it reads; each agent has its own starter questions (AI
  Trader: "Why did you buy on 16 Sep?", "What would you do now?", "Which lessons are you using?").
- 👍, 👎 with a correction, and `/remember` save for the agent being talked with; the line under an answer names the
  memories it was given.

**On Telegram:** `/trader …`, `/reviewer …`, `/news …`, `/incident …`, `/technical …`, `/options …`, `/macro …`,
`/fundamental …`, `/data …`, `/compliance …` or `/research …` asks that agent; the chat stays with it, so a
follow-up needs no prefix, until `/assistant`, `/new` or half an hour of quiet brings back the Desk Assistant. A prefix
alone switches without asking. An answer from another agent than the Assistant names it under the text.

## Ira on the phone

The owner (12 Oct 2026): "Use Ira on my phone directly, like Siri or Gemini." Two ways in, both for an active admin
only, as every AI endpoint is:

- **The Ira app, `/ira`**: a full-screen page made for a phone, installable on Android and iPhone.
- **"Hey Siri, Ira"**: an Apple Shortcut that dictates the question, sends it to `POST api/Ira/ask` with a phone token,
  and speaks the answer.

### The Ira app

`/ira` is the console's own conversation, drawn for a phone. AI → Assistant and `/ira` share one engine
(`web/src/pages/ai/useAssistantSession.ts`): the conversations per agent, the streaming ask, the mic, spoken replies and
hands-free behave the same on both, and the rows are the same (source `console`).

- **Outside the console's chrome**: no top bar or tabs. A header with Ira's state ("Ready", "Recording", "Reading the
  desk…", "Speaking", "Listening for "Ira""), the agent in a chip, and a settings button.
- **One big mic.** Hold it and speak, let go to ask; or tap it, speak, and tap it again to ask (Cancel drops the take).
  Hands-free ("Ira, …") on its right, spoken replies on its left. Spoken replies are **on** by default here, kept per
  viewer under `openfno.ira.speak` (the console's switch stays off by default). While an answer streams the mic is a
  stop button. "Type" opens a text box.
- **The conversation** in large bubbles: the question (🎙 when it was heard), then the answer in the console's renderer
  (`AnswerText`: tables, lists, code), compact; the model, seconds and call under it. An answer that proposed an action
  ends in the console's confirm card (`AssistantActions`), PIN and all.
- **Actions proposed from the phone's Shortcut** wait at the top ("From "Hey Siri, Ira"") with the same card, read every
  15 s from `GET api/Ira/actions`.
- **Sheets**: the agent picker (Desk Assistant by default, remembered under `openfno.ira.agent`); settings: the theme
  (dark by default, as the console), installing, the Phones box, the Action PIN, a new conversation, the console, sign
  out.
- **Sizes**: built at 390 px; text 15 px, inputs 16 px (an iPhone zooms in on a smaller field); the header, the dock and
  the sheets pad themselves from the notch and the home indicator; no horizontal scroll (a wide table scrolls in its
  own box).

**Signing in.** An iPhone's home-screen app keeps storage of its own, apart from Safari, so its first launch is always
signed out. `/ira` sends a visitor to the console's `/login` with where to come back to (the same navigation state
`RequireAuth` uses, read by `returnTarget` in `lib/modules.ts`), and the sign-in page returns to `/ira`. A signed-in
trader is told that Ira is for the desk's admin.

**Installing.**

| Piece | What |
| --- | --- |
| `ira.webmanifest` | Name and short name "Ira", `start_url` and `scope` `/ira`, `display: standalone`, portrait, theme and background `#070b11` (the console's `--bg0`), icons 192 and 512 (`any`) and 512 (`maskable`) |
| Icons | `public/brand/ira-*.png`: five candles standing as a voice's level meter, in the brand gradient (`--brand-hi` to `--live`) on the console's ground. Drawn once in `web/scripts/ira-icons.mjs`, which writes the SVG sources (`ira-mark.svg`, `ira-maskable.svg`) and renders the PNGs with headless Chrome: `node web/scripts/ira-icons.mjs` |
| `ira.html` | The built `index.html` with Ira's manifest, `apple-touch-icon` (180 px, full bleed), `apple-mobile-web-app-title` "Ira", tab icon, title and `noindex`, written by the build (`src/lib/iraShell.ts`); the build fails if `index.html` loses a line it replaces. The API serves it for `/ira` and `/ira/…` (`ConsoleSite`), so a phone reads Ira's head before any script runs; a `wwwroot` without it serves `index.html` |
| `ira-sw.js` | A service worker, scope `/ira`, registered in production builds. It keeps the shell (the page network first, the hashed bundles, the icons, the fonts) so the app opens with no network and says "Offline". It never answers or keeps `/api` or `/hubs`: a question, an answer, a token, a PIN or a recording never touches it |

The static files are served before any fallback, as `application/manifest+json` and `text/javascript`. A missing
`*.webmanifest` or `ira-sw.js` answers 404, never the console's HTML. The content-security policy already allows them
(`manifest-src 'self'`, `worker-src 'self' blob:`), and `Permissions-Policy: microphone=(self)` covers `/ira`.

**The install hint** (`lib/ira.ts installHint`): on Android (Chrome, Edge, Samsung Internet) an "Install Ira" button
from the browser's own `beforeinstallprompt`; on an iPhone or iPad, "tap Share, then Add to Home Screen"; nothing once
installed (display mode standalone, or iOS's `navigator.standalone`) or once dismissed. On Android, "Hey Google, open
Ira" opens the installed app.

### "Hey Siri, Ira"

`POST api/Ira/ask` with `Authorization: Bearer <phone token>` and `{ "text": "...", "agent"?: "desk-assistant" }`
answers `{ text, spoken, callId }`:

- `text`: the full answer;
- `spoken`: what Siri says: `VoiceText.Spoken` (no tables, code, links or citations; cut at a sentence to
  `MaxSpokenChars`), ending "The full answer is on the console, on the AI Calls page." where Telegram's says "the text
  above";
- `callId`: the answer's row on the Calls tab; `actionId` too when it proposed an action.

It asks through the same gateway as a console question (`IraPhoneAsk`): the agent's switch and chain, its tools and
memories, source **`phone`** (a chat source, so other agents answer as themselves), `RequestedBy` and `UserId` the
token's owner, and **the same AI rate limit** as his console questions (one bucket per user). The prompt gets one line:
the question was dictated on his phone, he hears a short spoken version (so lead with the answer), and an action is
confirmed in the Ira app. A phone keeps its last four questions and answers for half an hour, in memory, as Telegram's
chat does, so "and BANKNIFTY?" follows "How is NIFTY doing?" (conversation `ph-<token>-<random>`).

**An action.** The Desk Assistant may propose one from the phone, as from the console. It is stored as a console
action waiting for the PIN, and `spoken` is "I have proposed: …. Confirm it with your PIN in the Ira app." **Nothing
is carried out from this endpoint**: the PIN is typed in `/ira`, where the action waits at the top, or under the
answer that proposed it; it expires after `Ai:Actions:ConfirmSeconds` like any other.

**Refusals** carry `error` and a `spoken` line, so Siri says what went wrong instead of nothing:

| Status | When | Siri says |
| --- | --- | --- |
| 401 | No token, a wrong or revoked one, or its owner is no longer an active admin | "This phone's Ira token was not accepted. Make a new one in the Ira app's settings." |
| 400 | No text, over `MaxQuestionChars`, or an agent nobody talks with | "I did not get a question. Try again." and the like |
| 409 | The agent is switched off | "I cannot ask the … right now: it is switched off on the console's AI page." |
| 429 | The AI rate limit, with Retry-After | "That is a lot of questions in a short time. Try again in 3 minutes." |
| 503 | No model can be asked, or `Ai:Phone:Enabled` is off | "No model can be asked right now. Try again later." |
| 502 | Every model failed | "I could not get an answer just now: no model answered. Try again in a minute." |

**A slow answer.** Once the call has started, the response is opened (200, `application/json`, no transform) and a
single space goes out every 10 s until the JSON follows: Cloudflare cuts a response quiet for 100 s, and the phone's
request gives up after a quiet minute. Whitespace before a JSON value is valid JSON, so the Shortcut reads it as
usual. A refusal comes before the call starts, so it keeps its own status. A failure after the start is a 200 whose
object carries `error` and `spoken`.

### Phone tokens

- **Made** on the console by an admin for himself: the **Phones** box on AI → Assistant's side panel and in `/ira`'s
  settings (`POST api/Ira/phones { label }`). A token is `ira_` and 32 random bytes in base64url (47 characters).
- **Shown once**, in that answer. The desk keeps only its **SHA-256** (`ai_phone_tokens.TokenHash`, unique), with the
  label, who made it, when, when it was last used and when it was revoked. A copy of the table opens nothing; 256 random
  bits need no salt or slow hash.
- **Accepted on `POST api/Ira/ask` alone.** Its own authentication scheme (`IraPhone`, `IraPhoneAuthentication`) is
  named only by the `IraPhone` policy, which only `IraPhoneController` carries. The console's JWT handler leaves any
  `Bearer ira_…` alone (it is never validated or logged as a JWT), so on every other endpoint a phone token is no
  credential: 401. The principal it builds holds no role. The console's own sign-in does not open the phone's endpoint
  either.
- **Each use** reads the row again and the owner's account (an active admin now), and stamps `LastUsedUtc`.
- **Revoked** (`DELETE api/Ira/phones/{id}`) from the next request on; the row stays with `RevokedUtc`, and the phone's
  conversation is dropped.
- **Never in clear**: not stored, not logged (the log says "Ira phone: upendra made phone token #3 (Upendra's iPhone)",
  "… asked the Desk Assistant from Upendra's iPhone (token #3): call 912, 8.4 s", at Information), not in the activity
  log (it keeps no bodies).
- At most `MaxTokensPerUser` (5) working tokens per admin.

| `api/Ira` | Who | What |
| --- | --- | --- |
| `POST ask` | A phone token | The question, as above |
| `GET phones` | Admin | `{ enabled, maxTokens, tokens: [{ id, label, createdUtc, lastUsedUtc }] }`: his own, never a token |
| `POST phones` | Admin | `{ label }` (1 to 60 characters): `{ id, label, createdUtc, lastUsedUtc, token }`, the only time the token is shown; 409 when off, unnamed or at the cap |
| `DELETE phones/{id}` | Admin | Revokes one of his own; 404 for another's or one already revoked |
| `GET actions` | Admin | His actions proposed from the phone still waiting for the PIN: `[{ id, kind, summary, createdUtc, expiresUtc, callId }]`, confirmed with `POST api/Ai/actions/{id}/confirm` |

| `Ai:Phone` | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Off: `POST api/Ira/ask` answers 503 and no token can be made |
| `MaxTokensPerUser` | 5 | Working phone tokens one admin may hold |
| `MaxQuestionChars` | 2000 | The longest question a phone may send |

Ira on her own server reads the desk's data (news, movers, the chain, prices, the desk today, the paper runs, the desk server's health)
with a separate credential, a data token (`irad_…`) that opens only the read-only `GET /api/data/…` of its scopes (`desk`,
`market`, `server`); an outside reader such as Muse gets one of its own with fewer scopes, made in the Data tokens box here: see
[Ira's data gateway](ira_data_gateway.md#scopes). A phone token does not open it, nor a data token `POST api/Ira/ask`.

### The Shortcut, exactly

The Phones box lists these with the console's own address and a copy button; on the desk the address is
`https://www.openfno.com/api/Ira/ask`.

1. **New Shortcut**, named "Ira" (Siri runs a shortcut by its name).
2. **Dictate Text**: Language English (India), or Hindi; Stop Listening After Pause.
3. **Get Contents of URL**: `https://www.openfno.com/api/Ira/ask`, Method **POST**, Headers: `Authorization` =
   `Bearer <token>`, Request Body **JSON**: `text` = Dictated Text.
4. **Get Dictionary Value**: Get Value for `spoken` in Contents of URL.
5. **Speak Text**: Dictionary Value.

"Hey Siri, Ira" then runs it. **Android:** open `/ira` in Chrome, add it to the home screen (Install), and say "Hey
Google, open Ira".

**Tests** (no AWS, no NVIDIA, no phone: scripted models, a JWT signed with a test key): `IraPhoneTests` (a token is shown
once and only its SHA-256 kept; revoke works at once; a disabled or demoted owner's token opens nothing; over HTTP the
phone token opens `POST api/Ira/ask` and gets 401 on `api/Ai/voice`, `api/Ai/ask`, `api/Ai/actions/pin`, `api/Ira/phones`
and `api/Ira/actions`, while the console's JWT gets 401 on the ask; the token never appears in any log line; the ask's
row is source `phone` as the owner, with the conversation carried; an action proposed from the phone is spoken as
proposed, waits, is listed for the Ira app and is carried out by the console's confirm; the rate limit is shared and
answers 429 with Retry-After and a spoken wait; a slow answer is kept alive with spaces before valid JSON; the manifest
and the worker are served with their types, `/ira` gets its shell, a missing manifest is a 404); `web/src/lib/ira.test.ts`
(the route's gate and the return to `/ira` after signing in, the install hint, spoken replies on by default, the
Shortcut's steps, the manifest and its icons, the shell's head); `web/src/lib/voice.test.ts` (the shared session's
rules: hands-free's hold, why the mic or hands-free cannot start).

## Memory

The models do not learn: their weights are the provider's. What an agent learns is kept as **memories**, short
notes put into its system prompt on every call (`AiMemoryBook`). Each one can be read, edited, traced to where it
came from, and taken out. Every built agent has memory (`Ai:MemoryAgents`): the Desk Assistant from the morning of
1 Oct, the Trade Reviewer, News Analyst and Incident Explainer from that afternoon, once they were all switched on,
the AI Trader from 2 Oct, for the lessons it learns from its own days ([AI Trader](ai_trader.md#lessons)), and the four
desk analysts, the Validator, the Risk Memo, the Execution Reporter, the Data Curator, the Compliance Triage and the
Strategy Researcher from 10 Oct, when they were built.

| Kind | Written by | Used |
|---|---|---|
| `note` | The owner: `/remember` on Telegram, or Add a note on AI → Memory | At once |
| `correction` | The owner: 👎 on an answer with what it should have said; its question is kept as context | At once |
| `lesson` | The daily check: the Judge's one-line lesson from a question the Assistant got wrong. For the AI Trader, a reflection on one of its finished days | **Only after it passes its own test** |

A wrong lesson in the prompt would repeat its mistake on every answer, so each lesson is tested before it is used.
The Assistant is asked the question the lesson came from again, with the lesson on trial in its memory
(`AiAskInput.TrialMemoryIds`: read on that call alone). Two questions it got right are asked too.
- The lesson is used only if the first now passes and the other two still do.
- Otherwise it is dropped, with the reason: `check: did not fix its question` or `check: broke a right answer`.

An AI Trader lesson is tested on up to 16 of its past looks instead, each asked without it and with it, the answers
played on the recorded prices; it is used only if it adds ₹500 or more after charges, helps on as many looks as it
hurts and answers no worse ([AI Trader](ai_trader.md#lessons)).

Lessons once waited for the owner's approval. On 1 Oct the owner said he cannot keep answering yes or no, so the
evidence decides. He can still take any lesson out, and every lesson sits on Today and AI → Memory.

The check asks the Judge about at most `Ai:MaxLessonsPerCheck` (3) failed questions a day. It skips a kind of question
(the question with its numbers taken out) that already has a lesson, or had one dropped in the last 14 days.

**What reaches the prompt:**
- Only `active` memories of the agent that asks. Corrections come first, then notes, then lessons.
- While they fit `Ai:MemoryBudgetChars` (2,400) and `Ai:MemoryMaxItems` (12), all of them go.
- Past that, the question is embedded and the memories closest to it go. Any below the active model's lowest
  similarity (`Ai:MemoryMinScore`, 0.3, or `Ai:LocalEmbedding:MemoryMinScore`) stay out. If no embedding model answers, they are ranked by words
  ([When no embedding model answers](#when-no-embedding-model-answers)).
- They are introduced as guidance, not data: numbers still come from the tools, and a note that disagrees with a
  tool is out of date.
- A caller with its own system prompt, and a model's health test, get no memories.
- The AI Trader is that caller. The recall knows no day, and a replay of 16 Sep must not read a lesson learned on
  24 Sep. So it sends its own prompt with only what was known before the moment it decides (lessons from earlier days,
  notes written before), and names them (`AiAskInput.GivenMemoryIds`): its call keeps them like recalled ones.
- The owner's chat with the AI Trader goes through the recall, which then gives it what its next look reads: a
  lesson only once the day it was learned from is over.

**Outcomes.** Every call keeps the ids of the memories it was given (`ai_calls.MemoryIdsJson`). The owner's verdict
on an answer adds to `Ups` or `Downs` of each of those memories, and the check's grade adds to `CheckPasses` or
`CheckFails`. A memory is flagged for review in two cases:
- two 👎 and more 👎 than 👍;
- three failed check answers and more failed than passed.

The flag never retires anything; the owner decides. `GET memories/progress` shows by day the check's score, the
memories active that night and the owner's 👍 and 👎: whether memory is making the Assistant better, as numbers.

**Kept safe.** Texts are masked like the tools' output (a secret's shape, the server's name, addresses, home paths),
because a memory goes to the provider with every answer. A text is at most 600 characters. Embedding calls are rows
on the Calls tab under the pseudo-agent `memory`.

| Endpoint | What |
|---|---|
| `GET memories?agent=&status=` | The memories, their counts, the budget and the characters in use |
| `POST memories` | A note (active) |
| `PUT memories/{id}` | Edit the text; approve or restore (`active`), reject, retire |
| `POST calls/{id}/feedback` | 👍 `1`, 👎 `-1` with an optional correction, or `0` to take it back |
| `GET memories/progress?days=30` | The day-by-day effect |

## Adding a tool

1. Implement `IAiTool` in `src/AlgoTrading.Api/Services/AiTools/`:
   - take only query services;
   - return a projection;
   - pass free text through `AiToolFormat.Text`;
   - bound the rows.
2. Register it in `Program.cs`.
3. Add its name to `AiToolNames` and to the agent's `Tools` in `AiCatalog`, or its `ChatTools` for what it reads in a
   chat (name it in the agent's chat prompt too). `AiAgentChatTests` fails for a name with no tool or no registration.
4. Add it to `AiToolDataTests`, or `AiAgentChatToolTests` for a chat tool.

A tool that acts is not added this way: the Desk Assistant's five proposal tools are `AiToolNames.Actions`, never in an
agent's `Tools` or `ChatTools`, and offered by the gateway alone ([Actions (with a PIN)](#actions-with-a-pin)).

## Adding an agent

1. Build it: code that assembles its input from the desk's own data. The model reads that input; it never fetches
   anything itself.
2. In `AiCatalog.Agents`, set its entry to `Built: true`, with its system prompt, and a chat persona and chat tools
   so the owner can talk with it.
3. Call `AiGateway.AskAsync` with its key and `Source = "schedule"`, or `POST /api/Ai/ask` with the engine's service
   account (that path is not open to the Service role yet).

The switch, the chain, the rate limit and the audit row then apply to it without further work.
