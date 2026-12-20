# Message queue backlog growing

Topic: queue
Tags: queue, broker, rabbitmq, consumer, backlog, lag, messages

## Symptoms
- Ready messages in a queue keep growing.
- Consumers are connected but the ack rate is low or zero.

## Diagnosis
- List queues with depth and consumers: `rabbitmqctl list_queues name messages consumers`
- Look for poison messages that are redelivered again and again.
- Check consumer logs for exceptions and timeouts.

## Mitigation
- Scale out consumers: `kubectl scale deploy/<consumer> --replicas=<n+2>`
- Move poison messages to a dead-letter queue instead of requeueing them.
- Purge the queue only if the messages are safe to lose: `rabbitmqctl purge_queue <queue>`

## Rollback
- Purged messages cannot be restored; replay them from the source system or the dead-letter queue.
- Scale consumers back down once the backlog is drained.

## Verification
- Confirm queue depth is trending down: `rabbitmqctl list_queues name messages`
- Confirm the consumer ack rate matches the publish rate.
