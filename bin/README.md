# bin

`status.sh` is the supervisor's instrument panel. Read-only, safe to run any
time, changes nothing. It creates and drops a throwaway database to test the
migrations, and touches nothing else.

```
./bin/status.sh           full sweep
./bin/status.sh --brief   headline numbers only
```

Needs the database env vars. `source .envrc` first.
