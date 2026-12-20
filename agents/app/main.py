"""Agents service: stateless HTTP endpoints, one per agent. The .NET orchestrator owns
state, ordering, retries and the review loop; this service owns prompts, LLM calls and RAG."""
from __future__ import annotations

import logging
from contextlib import asynccontextmanager

from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse

from .agents import AgentDeps, InvestigatorAgent, PlannerAgent, ResearcherAgent, ResponderAgent, ReviewerAgent
from .config import Settings, get_settings
from .llm import LLMClient, LLMError
from .rag.knowledge import KnowledgeBase
from .rag.retriever import BM25Retriever, EmbeddingRetriever
from .tools.toolbox import McpToolBox
from .schemas import (
    InvestigatorRequest, InvestigatorResponse, PlannerRequest, PlannerResponse, ResearcherRequest, ResearcherResponse,
    ResponderRequest, ResponderResponse, ReviewerRequest, ReviewerResponse,
)

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s %(message)s")
log = logging.getLogger("agents")


def build_deps(settings: Settings) -> AgentDeps:
    llm = LLMClient(settings)
    kb = KnowledgeBase.from_dir(settings.knowledge_dir)
    if settings.retriever == "embeddings" and not settings.mock:
        retriever = EmbeddingRetriever(kb, llm)
    else:
        retriever = BM25Retriever(kb)
    toolbox = McpToolBox(settings.mcp_url) if settings.mcp_url else None
    return AgentDeps(settings=settings, llm=llm, kb=kb, retriever=retriever, toolbox=toolbox)


def create_app(settings: Settings | None = None, deps_factory=build_deps) -> FastAPI:
    settings = settings or get_settings()

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        deps = deps_factory(settings)
        app.state.deps = deps
        app.state.agents = {a.name: a for a in (
            PlannerAgent(deps), ResearcherAgent(deps), InvestigatorAgent(deps), ResponderAgent(deps), ReviewerAgent(deps))}
        consumer = None
        if settings.rabbitmq_url:
            from .messaging import AgentConsumer

            consumer = AgentConsumer(settings.rabbitmq_url, app.state.agents, settings.rabbitmq_prefetch)
            await consumer.start()
        log.info("agents ready: mode=%s model=%s retriever=%s runbooks=%d tools=%s",
                 "mock" if settings.mock else "llm", settings.llm_model, type(deps.retriever).__name__,
                 len(deps.kb.runbooks), settings.mcp_url or "none")
        yield
        if consumer:
            await consumer.stop()
        await deps.llm.aclose()

    app = FastAPI(title="OpsPilot agents", version="1.0.0", lifespan=lifespan)

    @app.exception_handler(LLMError)
    async def llm_error(_: Request, exc: LLMError):
        log.warning("llm error: %s", exc)
        return JSONResponse(status_code=502, content={"error": "llm_error", "detail": str(exc)})

    @app.get("/health")
    async def health(request: Request):
        deps: AgentDeps = request.app.state.deps
        return {"status": "ok", "mock": settings.mock, "model": settings.llm_model,
                "runbooks": len(deps.kb.runbooks), "tools": deps.toolbox is not None}

    @app.get("/agents")
    async def list_agents(request: Request):
        return [{"name": a.name, "description": a.description} for a in request.app.state.agents.values()]

    @app.post("/agents/planner", response_model=PlannerResponse)
    async def planner(req: PlannerRequest, request: Request):
        return await request.app.state.agents["planner"].run(req)

    @app.post("/agents/researcher", response_model=ResearcherResponse)
    async def researcher(req: ResearcherRequest, request: Request):
        return await request.app.state.agents["researcher"].run(req)

    @app.post("/agents/investigator", response_model=InvestigatorResponse)
    async def investigator(req: InvestigatorRequest, request: Request):
        return await request.app.state.agents["investigator"].run(req)

    @app.post("/agents/responder", response_model=ResponderResponse)
    async def responder(req: ResponderRequest, request: Request):
        return await request.app.state.agents["responder"].run(req)

    @app.post("/agents/reviewer", response_model=ReviewerResponse)
    async def reviewer(req: ReviewerRequest, request: Request):
        return await request.app.state.agents["reviewer"].run(req)

    return app


app = create_app()
