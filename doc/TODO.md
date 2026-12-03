# Open work

Completed work is recorded in the [development log](DEVELOPMENT.md).

## Restore and deployment verification

- [ ] **P0: Run isolated Azure restore drills.**
  - [CreateOnly Apply](../tool/source/LTRTool/RestoreApplication.cs) is
    implemented and exercised with local test doubles for both APIs.
  - Run the [isolated Azure drill](../README.md#175-isolated-azure-restore-drill)
    with a representative backup and a separate empty target for each API.
    Verify identities, counts, Gremlin endpoints and critical queries. Record
    results separately from export/checksum validation.
  - During the deployment drill, validate same-container server-side copy and
    measure worker traffic, copy duration, and storage costs.

## Gremlin

- [ ] **P0: Prepare a fixed-time graph source for the live drill (operator-owned).**
  - Choose the recovery time, restore to a temporary account with native PITR,
    and keep the graph static throughout export and retries. Configure the
    temporary account as the source; LTRTool does not provision, isolate,
    verify, or delete it.
  - Follow the [Gremlin source workflow](../README.md#111-gremlin-source-and-pitr)
    and manage retention across different temporary account names if needed.
- [ ] **P1: Verify live Gremlin export and restart on the isolated graph.**
  - Verify the read-only key role and cancellation during key retrieval on the
    isolated account.
  - Compare uninterrupted and resumed exports by identity, not only count,
    and measure RU cost before changing the traversal or concurrency.
  - Measure allocations and throughput before claiming a live performance
    gain from the JSON conversion change.
