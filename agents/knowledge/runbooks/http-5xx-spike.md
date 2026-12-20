# Spike of HTTP 5xx errors

Topic: http
Tags: http, 5xx, 500, 502, 503, errors, gateway, upstream

## Symptoms
- The 5xx rate is above 2% of requests.
- The gateway logs "upstream timed out" or "connection refused".

## Diagnosis
- Group errors by upstream and status in the gateway logs.
- Check health of upstream instances and recent deploys.
- Check dependencies: database, cache, message broker.

## Mitigation
- Take unhealthy instances out of the load balancer.
- If the spike started with a deploy, follow the deploy rollback runbook.

## Rollback
- Return instances to the load balancer after they pass health checks.

## Verification
- Confirm the 5xx rate is below 0.5% for 15 minutes.
