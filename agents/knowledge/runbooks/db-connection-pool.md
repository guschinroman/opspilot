# Database connection pool exhausted

Topic: db
Tags: database, postgres, connection, pool, timeout, sql

## Symptoms
- Errors like "timeout expired while obtaining a connection from the pool".
- Database CPU is normal but the app waits for connections.

## Diagnosis
- Count connections by state: `SELECT state, count(*) FROM pg_stat_activity GROUP BY state;`
- Find long-running queries: `SELECT pid, now() - query_start AS age, query FROM pg_stat_activity ORDER BY age DESC LIMIT 10;`

## Mitigation
- Terminate idle-in-transaction sessions older than 10 minutes: `SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE state = 'idle in transaction' AND now() - state_change > interval '10 minutes';`
- Raise the pool size slightly if the database has headroom.

## Rollback
- Terminated sessions roll back their open transactions; clients must retry.
- Restore the original pool size after the leak is fixed.

## Verification
- Confirm no pool timeout errors in the last 15 minutes.
- Confirm active connections stay below 80% of max_connections.
