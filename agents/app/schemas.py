"""Contracts shared by the agents. The .NET orchestrator mirrors these in C#."""
from typing import Literal

from pydantic import BaseModel, Field

Severity = Literal["low", "medium", "high", "critical"]
Risk = Literal["low", "medium", "high"]
ActionKind = Literal["diagnostic", "mitigation", "verification"]


class Incident(BaseModel):
    title: str = Field(min_length=3, max_length=200)
    description: str = Field(min_length=3, max_length=4000)
    service: str | None = None
    severity: Severity = "medium"


class AgentMeta(BaseModel):
    agent: str
    model: str
    mock: bool
    latency_ms: int = 0
    prompt_tokens: int | None = None
    completion_tokens: int | None = None


# ---------- Planner ----------
class PlanStep(BaseModel):
    id: str
    goal: str
    query: str = Field(description="Search query for the knowledge base")


class Plan(BaseModel):
    summary: str
    hypotheses: list[str] = Field(min_length=1, max_length=5)
    steps: list[PlanStep] = Field(min_length=1, max_length=6)


class PlannerRequest(BaseModel):
    incident: Incident


class PlannerResponse(Plan):
    meta: AgentMeta


# ---------- Researcher ----------
class Source(BaseModel):
    doc_id: str
    title: str
    score: float
    snippet: str


class Finding(BaseModel):
    step_id: str
    query: str
    sources: list[Source]
    notes: str


class ResearcherRequest(BaseModel):
    incident: Incident
    plan: Plan


class ResearcherResponse(BaseModel):
    findings: list[Finding]
    meta: AgentMeta


# ---------- Investigator ----------
class ToolCall(BaseModel):
    tool: str
    arguments: dict = Field(default_factory=dict)
    ok: bool = True
    duration_ms: int = 0
    result_preview: str = ""


class Evidence(BaseModel):
    topic: str | None = Field(default=None, description="queue, deploy, db, http, memory, disk, cpu or tls")
    observation: str
    tool: str | None = None


class RuledOut(BaseModel):
    topic: str
    reason: str


class InvestigationDraft(BaseModel):
    conclusion: str = Field(description="Most likely root cause in one or two sentences, based on the evidence")
    confirmed_topic: str | None = None
    evidence: list[Evidence] = Field(default_factory=list)
    ruled_out: list[RuledOut] = Field(default_factory=list)


class Investigation(InvestigationDraft):
    service: str | None = None
    skipped: bool = False
    tool_calls: list[ToolCall] = Field(default_factory=list)


class InvestigatorRequest(BaseModel):
    incident: Incident
    plan: Plan
    findings: list[Finding]


class InvestigatorResponse(Investigation):
    meta: AgentMeta


# ---------- Responder ----------
class Action(BaseModel):
    order: int
    kind: ActionKind
    title: str
    command: str | None = None
    risk: Risk = "low"
    rollback: str | None = None
    source: str | None = Field(default=None, description="doc_id of the runbook this action comes from")


class Proposal(BaseModel):
    root_cause_hypothesis: str
    actions: list[Action] = Field(min_length=1)
    status_update: str = Field(description="Short message for stakeholders")


class ResponderRequest(BaseModel):
    incident: Incident
    plan: Plan
    findings: list[Finding]
    investigation: Investigation | None = None
    feedback: str | None = Field(default=None, description="Reviewer feedback from the previous round")
    revision: int = 0


class ResponderResponse(Proposal):
    meta: AgentMeta


# ---------- Reviewer ----------
class Review(BaseModel):
    approved: bool
    score: int = Field(ge=0, le=10)
    issues: list[str]
    feedback: str


class ReviewerRequest(BaseModel):
    incident: Incident
    findings: list[Finding]
    investigation: Investigation | None = None
    proposal: Proposal


class ReviewerResponse(Review):
    meta: AgentMeta
