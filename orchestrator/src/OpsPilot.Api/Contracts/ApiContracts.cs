using System.ComponentModel.DataAnnotations;
using OpsPilot.Api.Domain;

namespace OpsPilot.Api.Contracts;

public sealed record CreateIncidentRequest(
    [property: Required, StringLength(200, MinimumLength = 3)] string Title,
    [property: Required, StringLength(4000, MinimumLength = 3)] string Description,
    string? Service,
    [property: RegularExpression("^(low|medium|high|critical)$")] string? Severity);

public sealed record RunStepDto(
    int Sequence, string Agent, int Revision, bool Succeeded, long DurationMs, DateTime StartedAt, object? Output);

public sealed record RunSummaryDto(
    Guid Id, string Title, string? Service, string Severity, RunStatus Status, int Revisions, DateTime CreatedAt, DateTime? CompletedAt);

public sealed record RunDetailsDto(
    Guid Id, string Title, string Description, string? Service, string Severity, RunStatus Status, int Revisions,
    DateTime CreatedAt, DateTime? CompletedAt, string? Error, Proposal? FinalProposal, Review? FinalReview,
    Investigation? Investigation, IReadOnlyList<ApprovalDto> Approvals, IReadOnlyList<RunStepDto> Steps);

public sealed record ApprovalDto(
    int ActionOrder, string Title, string? Command, string? Rollback, ApprovalDecision Decision,
    string? DecidedBy, string? Comment, DateTime? DecidedAt);

public sealed record ApprovalDecisionRequest(int ActionOrder, string Decision, string? Comment);

public sealed record ApprovalRequest(IReadOnlyList<ApprovalDecisionRequest>? Decisions, string? DecidedBy);
