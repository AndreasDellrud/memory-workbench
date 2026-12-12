# Discussion lifecycle and fresh-session validation

The local operator dashboard works with attributed discussion summaries. Each revision has a source ID and locator so the operator can identify its evidence. Companion recall returns a short reason for each match. Queries belong in POST bodies. Use synthetic text for joint trials and record case identifiers, counts, timings and revision numbers in trial reports.

## Use the operator dashboard

Open **Discussions**, enter the exact scope, and choose **Preview recall** with a cue. This lexical preview searches all sources in the exact scope. A restricted companion sees only the sources in its grant. Select a match to see its reason, the current summary and provenance. To inspect a known or retired thread, enter its exact thread ID and choose **Inspect thread**. Expand a historical revision to compare its wording and attribution.

**Correct summary** creates a new revision with an operator-correction label. The original source, locator and producer identity remain available. **Retire thread** removes a thread from recall and preserves its history for inspection. **Forget thread** requires typing the exact thread ID and confirming. It deletes the head and all revision content. The database retains hashes of the scoped thread and submission identifiers to reject delayed writes and replays. Use a new thread ID for a genuinely new discussion.

If another operator changes the revision or retires it while a forget dialog is open, inspect the updated state before confirming again. A receipt acknowledges a past write. On a retained thread, replaying an identical accepted request can return its original receipt even after retirement. Use recall or inspection to check current state.

When publishing a recall response, the server rechecks the selected heads and holds shared locks through the bounded response write and flush. A removal that wins the race suppresses the item. If publication wins, removal waits for that write. The network or a client can still deliver or display bytes the server already sent.

## Reproduce the producer checks

Run `node scripts/test-discussions-browser.mjs` from the checkout with Node 22 or later, Chromium, Docker, the locally available `postgres:18.3` image and the repository's .NET SDK. The script starts its own database, submits the v1 fixture to a restricted host, exercises the dashboard with browser input, then restarts the restricted host and checks replay and recall. It supplies its own synthetic credentials.

The solution tests include `DiscussionOperatorTests.cs` and `DiscussionLifecycleTests.cs`. Set `MEMORY_WORKBENCH_TEST_DATABASE` to a disposable PostgreSQL instance to exercise delayed recall, concurrent writes, legacy stored revisions and removal. The delayed inference tests use controlled vectors. The experimental model stays off.

## Joint producer and consumer trial (mwb-8pv.4)

Use a fresh disposable PostgreSQL database and the literal `fixtures/discussions/discussions-v1.json` fixture. Configure the restricted producer for the fixture's exact project `AgentOS`, caller `trial-agent` and source `trial`. Leave the embedding executable and model directory unset. Use the existing companion recall client. Stop the restricted host before opening the local operator UI against this database, and stop the operator host before restarting the restricted host. Keep each client session fresh so cached responses from a previous session cannot pass the test.

| State | Action | Expected consumer evidence |
| --- | --- | --- |
| Empty | Recall the fixture cue before submission. | Zero items. |
| Current | Send the fixture revision and recall its cue. | One item for `design-01`, revision 1, source `trial`, locator `discussion-01`. Preserve the uncertainty about capacity and dissent about the relay. |
| Isolation while current | Repeat the successful fixture cue with a second valid token for the same project and a disjoint source. With the original token also try a wrong-case scope and an unrelated cue. | Zero items for the second token, scope denial for wrong case, and abstention on the unrelated cue. Repeat the original authorized cue as a positive control. |
| Corrected | In the operator UI replace the summary with “The trial selected a hosted relay. Network reliability is uncertain.” Inspect both revisions. | A fresh session recalls revision 2 for “hosted relay” and zero items for “offline queue”. The consumer receives the current summary and reason. |
| Retired | Retire the inspected revision. Inspect the thread again by its exact ID. | History remains available to the operator. Both recall cues return zero items. A delayed producer update cannot reactivate it. |
| Forgotten | Inspect the retired thread, confirm forgetting and restart the producer. Retry the original revision request and try a fresh submission ID for the same thread. | No history or recall items. Neither write recreates the thread. |

For a fresh fixture, also race two edits from the same revision and delay a recall while removing its selected revision. Record the successful revision, conflict count and whether a superseded item reached the caller. Compare direct cues and paraphrases separately. Capture producer and consumer commits, startup mode, model setting, cold/warm latency, misses, false recalls and scope denials. The producer's HTTP and browser checks cover part of this matrix. Conversational quality and the owner's assessment belong to the joint trial with `agentos-1tl.4`.

## Backup and client copies

Forgetting acts on the active database. An older PostgreSQL dump, snapshot, replica or archived WAL can still contain the summaries. A restore from before forgetting can also predate the record that blocks replay. Keep inspection restores isolated and reconcile removals before any separately authorized return to service. Database deletion does not securely erase storage media, revoke a response already delivered to a client, or erase another application's chat history. Handle those copies under their own retention procedures. See [backup and inspection restore](backup-restore.md).
