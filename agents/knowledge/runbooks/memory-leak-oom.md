# Memory growth and OOM kills

Topic: memory
Tags: memory, oom, leak, restart, gc, heap

## Symptoms
- Containers restart with exit code 137 (OOMKilled).
- Memory grows steadily between restarts.

## Diagnosis
- Check restart reasons: `kubectl describe pod <pod> | grep -A3 "Last State"`
- Take a heap dump before the next restart: `dotnet-gcdump collect -p <pid>`

## Mitigation
- Do a rolling restart to buy time: `kubectl rollout restart deploy/<service>`
- Raise the memory limit by 25% as a temporary measure.

## Rollback
- Restore the original memory limit after the leak fix is deployed.

## Verification
- Confirm no OOMKilled events for 30 minutes: `kubectl get events --field-selector reason=OOMKilling`
- Confirm the memory graph is flat, not a sawtooth.
