# Disk almost full

Topic: disk
Tags: disk, storage, volume, logs, inode, no space left

## Symptoms
- Disk usage above 90%, or "No space left on device" in logs.
- Writes fail, databases switch to read-only.

## Diagnosis
- Find the biggest directories: `du -xh / --max-depth=2 | sort -rh | head -20`
- Check inode usage: `df -i`
- Check for deleted files still held open: `lsof +L1`

## Mitigation
- Rotate and compress logs: `logrotate -f /etc/logrotate.conf`
- Remove old container images: `docker image prune -a --filter "until=168h"`

## Rollback
- Images can be pulled again from the registry if a removed one is needed.

## Verification
- Confirm disk usage is below 75%: `df -h`
- Confirm the application writes succeed again.
