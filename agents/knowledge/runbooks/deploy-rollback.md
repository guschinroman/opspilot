# Rolling back a bad deploy

Topic: deploy
Tags: deploy, release, rollback, regression, version, change

## Symptoms
- Errors or latency started within minutes of a release.

## Diagnosis
- Compare the incident start time with the deploy history: `kubectl rollout history deploy/<service>`
- Read the diff of the release for risky changes (migrations, config).

## Mitigation
- Roll back to the previous revision: `kubectl rollout undo deploy/<service>`
- Freeze further deploys to the service until the cause is understood.

## Rollback
- Re-deploy the new version once a fix is ready; check that database migrations are backward compatible first.

## Verification
- Confirm the error rate returns to the pre-deploy baseline.
- Confirm the running image tag is the previous version: `kubectl get deploy/<service> -o jsonpath='{.spec.template.spec.containers[0].image}'`
