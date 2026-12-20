# High CPU usage on application hosts

Topic: cpu
Tags: cpu, load, throttling, latency, saturation

## Symptoms
- CPU above 90% for more than 10 minutes on one or more hosts.
- Request latency grows while traffic is flat.

## Diagnosis
- Find the hottest processes: `top -o %CPU -b -n 1 | head -20`
- Check whether the spike started right after a deploy.
- For .NET services, capture counters: `dotnet-counters monitor -p <pid> System.Runtime`

## Mitigation
- Scale out the service by one or two instances: `kubectl scale deploy/<service> --replicas=<n+2>`
- Enable rate limiting on the noisiest client at the gateway.

## Rollback
- Scale back to the previous replica count once CPU is below 60%.

## Verification
- Confirm CPU is below 70% for 15 minutes on the dashboard.
- Confirm p95 latency is back under the SLO.
