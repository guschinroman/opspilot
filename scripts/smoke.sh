#!/usr/bin/env bash
# End-to-end check against a running stack: submit an incident, wait for the agents,
# approve the high-risk actions like an on-call engineer would, then print the report.
set -euo pipefail
API="${API:-http://localhost:8080}"
json() { python3 -c "import sys, json; d = json.load(sys.stdin); print($1)"; }

# Wait until the orchestrator answers and reports its dependencies healthy.
for i in $(seq 1 60); do
  [ "$(curl -fsS "$API/health" 2>/dev/null)" = "Healthy" ] && break
  [ "$i" -eq 60 ] && { echo "orchestrator not healthy at $API/health" >&2; exit 1; }
  sleep 1
done

id=$(curl -fsS -X POST "$API/api/incidents" -H 'Content-Type: application/json' -d '{
  "title": "Orders queue keeps growing",
  "description": "RabbitMQ queue order-events has 250k ready messages and keeps growing since the 14:05 release. Consumers are connected but the ack rate is near zero.",
  "service": "order-processor",
  "severity": "high"
}' | json 'd["id"]')
echo "run: $id"

for _ in $(seq 1 60); do
  run=$(curl -fsS "$API/api/incidents/$id")
  status=$(echo "$run" | json 'd["status"]')
  case "$status" in
    awaiting_approval)
      decisions=$(echo "$run" | json '__import__("json").dumps([{"action_order": a["action_order"], "decision": "approve"} for a in d["approvals"] if a["decision"] == "pending"])')
      echo "approving high-risk actions: $decisions"
      curl -fsS -X POST "$API/api/incidents/$id/approvals" -H 'Content-Type: application/json' \
        -d "{\"decided_by\": \"smoke-test\", \"decisions\": $decisions}" >/dev/null ;;
    completed|needs_human_review)
      calls=$(echo "$run" | json 'len((d.get("investigation") or {}).get("tool_calls") or [])')
      echo "status: $status, MCP tool calls: $calls"
      [ "$calls" -gt 0 ] || { echo "expected the investigator to call MCP tools" >&2; exit 1; }
      curl -fsS "$API/api/incidents/$id/report"; exit 0 ;;
    failed) echo "$run"; exit 1 ;;
  esac
  sleep 1
done
echo "timed out, last status: $status" >&2
exit 1
