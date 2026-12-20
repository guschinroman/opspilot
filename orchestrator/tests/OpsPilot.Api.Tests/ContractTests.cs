using OpsPilot.Api.Contracts;

namespace OpsPilot.Api.Tests;

/// <summary>Guards the .NET <-> Python wire format (snake_case, nullable fields, meta).</summary>
public class ContractTests
{
    [Fact]
    public void Deserializes_a_python_responder_reply()
    {
        const string json = """
        {
          "root_cause_hypothesis": "Consumers cannot keep up with the message queue",
          "actions": [
            {"order": 1, "kind": "mitigation", "title": "Purge the queue", "command": "rabbitmqctl purge_queue <queue>",
             "risk": "high", "rollback": "Replay from the DLQ", "source": "queue-backlog"},
            {"order": 2, "kind": "verification", "title": "Queue depth goes down", "command": null, "risk": "low", "rollback": null, "source": null}
          ],
          "status_update": "We are on it.",
          "meta": {"agent": "responder", "model": "mock-heuristics", "mock": true, "latency_ms": 3, "prompt_tokens": null, "completion_tokens": null}
        }
        """;

        var p = Json.Deserialize<Proposal>(json)!;

        Assert.Equal("high", p.Actions[0].Risk);
        Assert.Equal("Replay from the DLQ", p.Actions[0].Rollback);
        Assert.Null(p.Actions[1].Command);
        Assert.Equal("responder", p.Meta!.Agent);
        Assert.Equal(3, p.Meta.LatencyMs);
    }

    [Fact]
    public void Serializes_requests_in_snake_case_without_meta()
    {
        var plan = new Plan("s", ["h"], [new PlanStep("s1", "g", "q")], new AgentMeta("planner", "m", true, 1));
        var req = new ResponderRequest(new Incident("t", "d", null, "high"), plan with { Meta = null }, [], null, "fix it", 1);

        var json = Json.Serialize(req);

        Assert.Contains("\"findings\":[]", json);
        Assert.Contains("\"feedback\":\"fix it\"", json);
        Assert.DoesNotContain("meta", json);
        Assert.DoesNotContain("\"service\"", json); // nulls are omitted
    }
}
