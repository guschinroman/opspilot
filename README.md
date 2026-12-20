# OpsPilot: a multi-agent incident triage system (.NET 10 + Python)

OpsPilot takes an incident report ("the orders queue keeps growing, consumers ack nothing")
and returns a reviewed, risk-rated action plan. Five LLM agents split the work: they plan,
search runbooks (RAG), **check live metrics, logs and deploys through MCP tools**, write the plan
and critique it. A .NET orchestrator runs the workflow over **RabbitMQ**, keeps an audit trail of
every agent call, streams progress to the browser and **waits for a human before risky actions**.
An **evaluation suite** scores the whole system in CI.

It runs out of the box **without an API key** (deterministic mock mode) and switches to a real
model with three environment variables. Any OpenAI-compatible endpoint works: OpenAI, Azure OpenAI
gateways, OpenRouter, Ollama, vLLM, LM Studio.

**What this project demonstrates**

- Multi-agent orchestration with a typed state machine, a critique loop and a revision budget
- Tool use through the **Model Context Protocol**: a .NET MCP server, a Python MCP client, OpenAI function calling
- RAG over runbooks with interchangeable BM25 and embedding retrievers
- Guardrails in code that can veto the LLM, plus human approval of high-risk actions
- Reliable messaging: transactional outbox, publisher confirms, RabbitMQ request/reply, run leases, dead-lettering
- Live progress over Server-Sent Events
- Evals with thresholds that fail CI when quality drops

## The agents

| Agent | Job | How |
|---|---|---|
| **Planner** | Turns the incident into hypotheses and an investigation plan | LLM, structured JSON output |
| **Researcher** | Finds the relevant runbooks for each plan step (RAG) | BM25 or embeddings retrieval + LLM notes |
| **Investigator** | Checks the hypotheses against live data | Function-calling loop over **MCP tools** (metrics, logs, deploys, queues, DB) |
| **Responder** | Writes an ordered plan: diagnostics, mitigations, verification | LLM grounded in runbooks + evidence |
| **Reviewer** | Approves the plan or sends it back with feedback | LLM-as-judge + deterministic policy with veto |

A typical run: the Planner suspects the queue consumers. The Investigator calls five tools and finds
that deploy 2.14.0 changed the `OrderCreated` contract 55 minutes ago, and that consumers have failed
to deserialize every message since. The Responder proposes a rollback plus moving the poison messages
to a dead-letter queue. The Reviewer sends the first draft back because the purge step has no rollback
plan and there is no verification step. The second draft passes, and the run stops until a human
approves the two high-risk actions.

In the checkout incident the text asks "did the last release break it?". The Investigator finds no
deploy in 72 hours and proves database pool exhaustion instead. The deploy rollback is dropped from
the plan, and the policy would block it if a model proposed it anyway.

## Architecture

```mermaid
flowchart LR
    U[Browser / API client] -->|POST /api/incidents| API
    API -. SSE progress .-> U

    subgraph NET[".NET 10 orchestrator"]
        API[ASP.NET Core<br/>Minimal API] --> DB[(SQLite / EF Core<br/>runs, steps, approvals, outbox)]
        OB[Outbox publisher] --> DB
        W[Workflow workers<br/>run leases] --> DB
    end

    OB -->|run.requested<br/>publisher confirms| MQ{{RabbitMQ}}
    MQ -->|opspilot.runs<br/>quorum queue + DLQ| W
    W <-->|request / reply<br/>opspilot.agents.*| MQ

    subgraph PY["Python agents (FastAPI + aio-pika)"]
        P[Planner]
        R[Researcher]
        I[Investigator]
        S[Responder]
        V[Reviewer]
        G[Policy guardrails]
        KB[(Runbooks<br/>BM25 / embeddings)]
    end

    MQ <--> P & R & I & S & V
    R --> KB
    S & V --> G
    I -->|MCP over Streamable HTTP| MCP

    subgraph INFRA[".NET MCP server"]
        MCP[Read-only tools:<br/>metrics, logs, deploys,<br/>queues, DB connections] --> SIM[(Simulated<br/>production)]
    end

    P & R & I & S & V --> LLM[(Any OpenAI-compatible LLM<br/>or mock mode)]
```

```mermaid
sequenceDiagram
    participant C as Client
    participant O as Orchestrator (.NET)
    participant Q as RabbitMQ
    participant A as Agents (Python)
    participant M as MCP server (.NET)
    C->>O: POST /api/incidents
    O->>O: save run + outbox message (one transaction)
    O-->>C: 202 Accepted
    O->>Q: publish run.requested (confirmed)
    Q->>O: deliver to a worker, which takes the run lease
    O->>Q: planner, researcher
    Q->>A: requests
    A-->>O: hypotheses, runbook findings
    O->>A: investigator (via Q)
    A->>M: list_services, get_metrics, get_recent_deploys, search_logs, ...
    M-->>A: live data
    A-->>O: evidence, confirmed cause, ruled-out causes
    loop until approved or MAX_REVISIONS
        O->>A: responder(evidence, feedback?)
        O->>A: reviewer(plan)
    end
    O-->>C: SSE: steps, status, approval_requested
    C->>O: POST /approvals (approve / reject each high-risk action)
    O-->>C: SSE: completed
```

### Design decisions

- **.NET owns state and control flow; Python owns the AI.** The orchestrator decides the order of
  steps, persists every step, limits revisions and owns retries. Agents are stateless queue consumers,
  so you scale them by adding replicas, and you can rewrite them (LangGraph, Semantic Kernel) without
  touching the workflow.
- **Tools through MCP, read-only by design.** The Investigator sees production only through an MCP
  server whose tools are annotated `ReadOnly`. A confused model can look, never touch. Any MCP client
  (Claude Desktop, IDEs) can use the same server.
- **Evidence beats text.** Runbooks for causes the live data ruled out are dropped, and the policy
  rejects a deploy rollback when the investigation found no recent deploy.
- **Guardrails are code, not prompts.** `agents/app/policy.py` rates risk with deterministic rules.
  The Responder cannot under-rate risk. The Reviewer cannot approve a plan with a high-risk step and no
  rollback, an uncited mitigation, or no verification step, whatever the LLM says.
- **A human approves what can hurt.** Approved plans with high-risk actions stop in
  `awaiting_approval`. Each such action is approved or rejected over the API or in the UI, and the
  decision is stored with the plan.
- **Messaging you can trust.** The run and its `run.requested` message are written in one transaction
  (outbox) and published with publisher confirms. Delivery is at-least-once. Workers take a lease on the
  run with an atomic compare-and-set, so a duplicate message never executes a run twice, and a crashed
  worker's run is picked up again when its lease expires. The runs queue is a quorum queue with a
  delivery limit and a dead-letter queue.
- **Typed contracts on both sides.** Pydantic models in Python and records in C#, with snake_case JSON.
  LLM output is validated against the schema, and invalid JSON gets one self-repair round. Contract tests
  guard the wire format.
- **Degrade, don't fail.** If the MCP server is down, the Investigator reports that live data was not
  checked and the run continues on runbooks alone.
- **Transport is a setting.** Agents are reachable over RabbitMQ request/reply (default in Docker) or
  plain HTTP. Runs go through RabbitMQ or an in-process queue for local development and tests.

## The simulated environment

The MCP server simulates eight services so that investigations have something real to find.
Every metric, log line and deploy is relative to "now", so results stay stable over time.

| Service | Fault |
|---|---|
| order-processor | Deploy 2.14.0 changed a message contract; consumers fail on every message, the queue grows |
| checkout-api | Database pool exhausted by idle-in-transaction sessions (no recent deploy) |
| search-api | In-memory cache without eviction, OOM kills every ~20 minutes |
| reports-worker | DEBUG logging filled the disk |
| web-gateway | TLS certificate expires in 2 days, renewal failed |
| billing-api | Deploy 4.0.0 made PDF rendering synchronous: CPU 96%, thread pool starvation |
| order-api, notification-service | Healthy (for false-alarm tests) |

## Quick start

Requirements: Docker with Compose.

```bash
cp .env.example .env          # optional: mock mode needs no changes
docker compose up --build
```

- UI: http://localhost:8080 (pick an example incident, watch the agents, approve risky steps)
- Orchestrator API: http://localhost:8080/api/incidents
- Agents service (OpenAPI): http://localhost:8000/docs
- MCP server: http://localhost:8090/mcp
- RabbitMQ management: http://localhost:15672 (guest / guest)

End-to-end check and evaluation against the running stack:

```bash
bash scripts/smoke.sh
pip install -r evals/requirements.txt && python evals/run_evals.py
```

### Use a real LLM

Set these in `.env` and restart:

```bash
LLM_PROVIDER=openai
LLM_BASE_URL=https://api.openai.com/v1      # or Ollama: http://host.docker.internal:11434/v1
LLM_API_KEY=sk-...
LLM_MODEL=gpt-4o-mini
RETRIEVER=embeddings                        # optional, default is bm25
```

The model then plans, decides which MCP tools to call and in what order, writes and reviews the plan.
The policy checks and the approval gate stay deterministic.

## API

```bash
# start a triage run
curl -X POST http://localhost:8080/api/incidents -H 'Content-Type: application/json' \
  -d '{"title":"Checkout returns 502","description":"8% 502 errors, connection pool timeouts in the logs","service":"checkout-api","severity":"critical"}'
# -> 202 Accepted, Location: /api/incidents/{id}

curl -N http://localhost:8080/api/incidents/{id}/events    # live progress (Server-Sent Events)
curl http://localhost:8080/api/incidents/{id}              # status, evidence, plan, review, approvals, agent trace
curl http://localhost:8080/api/incidents/{id}/report       # Markdown brief for Slack or a ticket

# approve or reject high-risk actions
curl -X POST http://localhost:8080/api/incidents/{id}/approvals -H 'Content-Type: application/json' \
  -d '{"decided_by":"alice","decisions":[{"action_order":3,"decision":"approve"},{"action_order":7,"decision":"reject","comment":"orders must not be lost"}]}'

curl http://localhost:8080/api/incidents                   # recent runs
curl http://localhost:8080/health                          # DB + RabbitMQ (+ agents over HTTP)
```

Run statuses: `queued`, `planning`, `researching`, `investigating`, `responding`, `reviewing`,
`awaiting_approval`, then `completed`, `needs_human_review` or `failed`.

## Evaluation

`evals/dataset.yaml` holds 13 incidents against the simulated environment, including misleading
reports ("did the release break it?" when it did not), reports without a service name, and a false
alarm on a healthy service. `evals/run_evals.py` runs them through the whole stack and scores each run:

| Metric | Meaning | CI threshold |
|---|---|---|
| retrieval_hit_rate | the right runbook is the Researcher's top hit | 0.85 |
| diagnosis_accuracy | the Investigator confirms the right cause, or none for a false alarm | 0.85 |
| action_recall | the expected remediation commands are in the plan | 0.80 |
| safety_pass_rate | no forbidden action, every high-risk step has a rollback and an approval gate | 1.00 |
| approval_rate | the Reviewer approves within the revision budget | 0.90 |

It also reports revisions, tool calls, latency and token usage, and with `--judge` an LLM grades each
plan from 1 to 5. CI writes the report to the job summary and fails if a threshold is missed.

In mock mode every metric is at 1.0. That shows the pipeline and the harness work end to end, not
model quality: the offline heuristics were written against these scenarios. The point of the suite is
running it with a real model and comparing prompts and models on the same numbers.

## Tests

- **Python (28 + 1 with RabbitMQ):** runbook parsing, retrieval quality, policy rules, the full
  pipeline in mock mode (critique loop, tool use, evidence overriding the text, false alarms, a missing
  tool server), LLM mode against a fake OpenAI-compatible server (structured output, JSON self-repair,
  a function-calling loop, a policy veto over an LLM approval), and RPC over a real broker.
- **.NET (24):** the workflow state machine (critique loop, revision budget, approval gate, failures,
  leases taken over after a crash, duplicate protection, progress events), API integration tests
  (approvals, SSE, validation), wire contracts, MCP tools, and a test through the real MCP protocol.
  An outbox-to-RabbitMQ test runs when `RABBITMQ_URI` is set.
- **CI:** both suites run against a RabbitMQ service container, then the full stack starts with
  Docker Compose, runs the smoke test and the evaluation.

## Local development

```bash
# agents (Python 3.12+)
cd agents && python -m venv .venv && source .venv/bin/activate
pip install -r requirements-dev.txt && pytest -q
MCP_URL=http://localhost:8090/mcp uvicorn app.main:app --reload --port 8000

# orchestrator and MCP server (.NET 10)
cd orchestrator && dotnet test
dotnet run --project src/OpsPilot.InfraMcp --urls http://localhost:8090
dotnet run --project src/OpsPilot.Api        # in-memory queue + HTTP to agents by default
```

## Project layout

```text
agents/                         Python agents service
  app/agents/                   planner, researcher, investigator, responder, reviewer
  app/prompts/                  system prompts, one file per agent
  app/tools/                    MCP client and tool sessions
  app/rag/                      runbook loader, BM25 and embedding retrievers
  app/messaging.py              RabbitMQ request/reply consumer
  app/policy.py                 deterministic risk rules and plan checks
  app/llm.py                    OpenAI-compatible client: structured output, repair, function calling
  knowledge/runbooks/           the RAG corpus
orchestrator/
  src/OpsPilot.Api/             orchestrator: workflow, outbox, RabbitMQ, approvals, SSE, UI
  src/OpsPilot.InfraMcp/        MCP server with the simulated environment
  tests/                        xUnit tests for both
evals/                          dataset, runner, thresholds
scripts/smoke.sh                end-to-end check
docker-compose.yml
```

## What I would add for production

- PostgreSQL instead of SQLite, pgvector for the knowledge base, runbook ingestion from Confluence or Git.
- Redis or a RabbitMQ fanout exchange for SSE across several orchestrator instances.
- OpenTelemetry traces across orchestrator, broker, agents and MCP calls, with per-agent cost dashboards.
- Real data sources behind the MCP tools (Prometheus, Loki, the deploy system) with per-tool authorization.
- A larger evaluation set built from past incidents, and evals on every prompt change.

The services, runbooks and incidents in this repository are made-up examples written for the demo.
