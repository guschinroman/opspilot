using System.Text;
using OpsPilot.Api.Contracts;
using OpsPilot.Api.Domain;

namespace OpsPilot.Api.Endpoints;

/// <summary>Renders a run as a Markdown incident brief, ready to paste into Slack or a ticket.</summary>
public static class ReportRenderer
{
    public static string ToMarkdown(IncidentRun run)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {run.Title}");
        sb.AppendLine();
        sb.AppendLine($"**Severity:** {run.Severity}  ");
        if (run.Service is not null) sb.AppendLine($"**Service:** {run.Service}  ");
        sb.AppendLine($"**Status:** {run.Status}  ");
        sb.AppendLine($"**Review rounds:** {run.Revisions + 1}");
        sb.AppendLine();

        if (run.Error is not null)
        {
            sb.AppendLine($"> Run failed: {run.Error}");
            return sb.ToString();
        }

        var proposal = Json.Deserialize<Proposal>(run.FinalProposalJson);
        var review = Json.Deserialize<Review>(run.FinalReviewJson);
        if (proposal is null)
        {
            sb.AppendLine("_The agents are still working on this incident._");
            return sb.ToString();
        }

        sb.AppendLine("## Likely cause");
        sb.AppendLine(proposal.RootCauseHypothesis);
        sb.AppendLine();

        var investigation = Json.Deserialize<Investigation>(
            run.Steps.LastOrDefault(s => s.Agent == "investigator" && s.Succeeded)?.OutputJson);
        if (investigation is { Skipped: false })
        {
            sb.AppendLine($"## Evidence from live data ({investigation.ToolCalls?.Count ?? 0} tool calls)");
            foreach (var e in investigation.Evidence)
                sb.AppendLine($"- {e.Observation}{(e.Tool is null ? "" : $" _({e.Tool})_")}");
            foreach (var r in investigation.RuledOut)
                sb.AppendLine($"- Ruled out **{r.Topic}**: {r.Reason}");
            sb.AppendLine();
        }
        sb.AppendLine("## Action plan");
        foreach (var a in proposal.Actions.OrderBy(a => a.Order))
        {
            var risk = a.Risk == "low" ? "" : $" **[{a.Risk} risk]**";
            var approval = run.Approvals.FirstOrDefault(x => x.ActionOrder == a.Order);
            var gate = approval is null ? "" : approval.Decision switch
            {
                ApprovalDecision.Pending => " ⏳ waiting for approval",
                ApprovalDecision.Approved => $" ✅ approved by {approval.DecidedBy}",
                _ => $" ❌ rejected by {approval.DecidedBy}{(approval.Comment is null ? "" : $": {approval.Comment}")}",
            };
            sb.AppendLine($"{a.Order}. _{a.Kind}_: {a.Title}{risk}{gate}");
            if (a.Command is not null) sb.AppendLine($"   `{a.Command}`");
            if (a.Rollback is not null) sb.AppendLine($"   Rollback: {a.Rollback}");
            if (a.Source is not null) sb.AppendLine($"   Source: runbook `{a.Source}`");
        }
        sb.AppendLine();
        sb.AppendLine("## Status update for stakeholders");
        sb.AppendLine(proposal.StatusUpdate);

        if (review is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"## Review: {(review.Approved ? "approved" : "needs a human decision")} (score {review.Score}/10)");
            foreach (var issue in review.Issues) sb.AppendLine($"- {issue}");
            if (review.Issues.Count == 0) sb.AppendLine(review.Feedback);
        }

        sb.AppendLine();
        sb.AppendLine("## Agent trace");
        sb.AppendLine("| # | Agent | Revision | Duration | OK |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var s in run.Steps.OrderBy(s => s.Sequence))
            sb.AppendLine($"| {s.Sequence} | {s.Agent} | {s.Revision} | {s.DurationMs} ms | {(s.Succeeded ? "yes" : "no")} |");
        return sb.ToString();
    }
}
