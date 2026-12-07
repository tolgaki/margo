# Margo.Cloud.Orchestrator: porting notes

Port of `orchestrator.py` (Python hosted runtime, removed at the cutover) (one inbound activity: identity, manager lookup, one-to-one
rule, tokens, the turn under the state lease), `office.py` (requests from other people as untrusted candidates),
`replies.py` (the manager's `Replies to other people` setting and `ReplyGate`) and `statesync.py` (the leased Blob
bundle). The Python code is the specification; everything not listed under "Deliberate deviations" is meant to behave
the same.

## What maps to what

### orchestrator.py

| Python | C# | Notes |
| --- | --- | --- |
| `TURN_CALL_BUDGET`, `STATE_CALL_BUDGET`, `PERSONAL` | `Orchestrator.TurnCallBudget`, `StateCallBudget`, `Personal` | 40, 40, `personal` |
| `VOICE_UNAVAILABLE`, `NO_MANAGER`, `MANAGER_UNKNOWN`, `GROUP_REFUSED`, `STATE_UNSAFE`, `TURN_FAILED` | `Orchestrator.VoiceUnavailable`, `NoManager`, `ManagerUnknown`, `GroupRefused`, `StateUnsafe`, `TurnFailed` | Identical text (a test compares them with the Python module), except `GroupRefused`: deliberate deviation, see [the manager in a room](#the-manager-in-a-room) |
| `REPLIES_COMMAND`, `VOICE_COMMAND` | `ManagerCommands.ReplyMode(text)`, `ManagerCommands.IsVoice(text)` | Matched by hand with Python's `\s` and `IGNORECASE` tables (see deviation 6) |
| `ManagerLookupFailed` | `ManagerLookupFailedException` | Message is the guard status, or `no status` |
| `TurnTokens(tokens)`, `.token_for(subject)` | `TurnTokens(IReadOnlyDictionary<string,string?>) : ITokenProvider`, `TokenFor` | `TokenUnavailableException("<subject> token not available for this turn")`; no fallback |
| `_manager_from(result)` | `ManagerDirectory.From(GuardResult)` returning `Manager(Id, DisplayName)` or null | 404-only error is "no manager"; any other non-ok status throws |
| `set_reply_mode(preferences, mode)` | `ReplySetting.SetReplyMode(path, mode)` | Strict UTF-8, universal newlines, every setting line replaced or one appended, file 0600, directory 0700 |
| the notes after `/replies MODE` | `ReplySetting.ChangedNote(mode)` | |
| `Orchestrator(engine=, transport=, state_root=, store_for=, principal_access=, recorder=, instance=, state_container=, voice_url=)` | `Orchestrator(Engine, IWorkIQTransport, stateRoot, Func<string, ILeaseStore> storeFor, OrchestratorOptions)` | Options: `PrincipalAccess`, `GuardRecorder`, `StateRecorder`, `Instance` (`AgentInstance`), `StateContainer`, `VoiceUrl`, `StateCliCommand`, `StateRenewInterval`, `Logger` |
| the `event` dict | `InboundEvent` record | `agent_identity_id`, `agent_user_id`, `sender_id`, `sender_name`, `conversation_id`, `conversation_type`, `activity_id`, `channel`, `text` |
| `handle(event, get_token)` returning `{"reply", "status"}` | `HandleAsync(InboundEvent, Func<string, Task<string?>> getToken, CancellationToken)` returning `TurnReply(Reply, Status)` | `TurnReply.ToJsonObject()` is the dict; statuses in `TurnStatuses` |
| `_paths(account)` | `Orchestrator.Paths(account)` | `StateStore.StatePath(account, stateRoot)` (State.Core's `margo_store.state_path`) and `preferences.md` beside the database |
| `state_sync(binding)` | `Orchestrator.StateSyncFor(binding)` | Per-instance container with a `sha256(account)[:40]/` prefix, else `StateSync.ContainerName(account)` |
| `_manager(event, margo_token)` | private `LookUpManagerAsync` | Bootstrap binding with manager `unbound-manager`, guard budget 1, `fetch` `/me/manager?$select=id,displayName`, `on_data_of: self`, unattended, on every turn |
| `_run`, `_state_commands`, `_manager_turn`, `_third_party_turn` | private `RunAsync`, `NewStateCommands`, `ManagerTurnAsync`, `ThirdPartyTurn` | |
| `_conversations` (continuity map), `_initialised` | `ConversationStore` (internal), a `ConcurrentDictionary` | Key `sha256(account + "|" + conversation_id)`; the value is the conversation's items, not a response ID (deviation 12); `_initialised` is cleared when the local copy is replaced (deviation 15) |
| `logger = logging.getLogger("margo.autopilot")` | `OrchestratorOptions.Logger` (`ILogger`) | Same messages: `manager lookup failed: <status or exception type>` (warning), `turn failed` (error, with the exception) |

Every status of `handle` is reached by the port and by a test: `no_agent_token`, `wrong_instance`, `invalid_binding`,
`manager_lookup_failed`, `no_manager`, `group_refused`, `state_unsafe`, `error`, `answered`, `stopped`, `voice_link`,
`setting_changed`, `queued`; and the three the port adds (deviations 13, 14 and 17): `duplicate`, `busy`, `rate_limited`.

Order and rules, as in Python: Margo's token first (an exception from the getter counts as none); the instance check
(per-instance hosting); the manager lookup through the guard with Margo's own token on every turn (a changed manager is a
different account and different state); notices only in a one-to-one Teams chat with a sender (mail is never one-to-one);
mail is never a conversation turn, even from the manager; the manager outside a one-to-one chat is refused before any
token, state or model call; the principal token is requested only for the manager and only under `obo`; the turn runs
under `StateSync`; for the manager the ledger is created and closed, memory and task state are initialized once per
account (`StateCommands.InitialiseAsync`), then `/voice`, `/replies MODE` or the engine (attended, guard budget 40, state
budget 40, office reader, the manager's preferences, the conversation carried in memory; deviation 12); for anyone else the
message is queued as a candidate and the reply gate decides (`approve` is treated as `none`; mail always `none`). A
`SyncException` is `state_unsafe`, or `busy` when the lease was not taken (deviation 14; notice to the manager only); any other failure is `error` (notice to the manager
only, logged).

### office.py

| Python | C# |
| --- | --- |
| `OFFICE_FAMILY`, `CONVERSATION_FAMILY`, `CONVERSATION_SCOPE`, `OFFICE_NOTE`, `EXCERPT_LIMIT` | `OfficeQueue.OfficeFamily`, `ConversationFamily`, `ConversationScope`, `OfficeNote`, `ExcerptLimit` |
| `_conversation_key(sender_id, conversation_id)` | `OfficeQueue.ConversationKey` |
| `OfficeQueue(ledger)`, `.record(...)`, `.seen_before(...)`, `.pending(limit=20)` | `OfficeQueue(Ledger)`, `Record(channel, externalId, senderId, senderName, text, conversationId, observedAt)`, `SeenBefore`, `Pending(limit)` |
| `OfficeReader(open_ledger)`, `.pending(limit)` | `OfficeReader(Func<Ledger>, limit) : IOfficeRequests` (the engine's interface), `Pending()`, `PendingAsync()` |

Through State.Work's public API only: `Ledger.Source` (the per-sender-and-conversation marker source, then the request
source with the untrusted evidence), `Ledger.Ingest` (a candidate, claim key `office:<channel>:<id>`),
`Ledger.FindSource` (one indexed lookup for "written here before"), `Ledger.List("decisions")`. The excerpt is
`text.strip()[:500]` in code points, or `(no text)`; names fall back to `(unknown)`/`someone`; a missing message ID
fails in the ledger as Python's `None` does (and is formatted `None` in the web link and claim key). `Pending`'s limit
is checked after an item is added, as in Python.

### replies.py

| Python | C# |
| --- | --- |
| `NONE`, `ACKNOWLEDGE`, `APPROVE`, `MODES` | `ReplyModes.None`, `Acknowledge`, `Approve`, `All` |
| `SETTING_LABEL`, `ACKNOWLEDGEMENT`, `_SETTING` | `ReplyPolicy.SettingLabel`, `Acknowledgement`, private regex (ASCII classes only, multiline) |
| `load_reply_policy(markdown)` -> `{"mode", "issues"}` | `ReplyPolicy.Load(string?)` -> `ReplyPolicy(Mode, Issues)` |
| `ReplyGate(binding, mode, journal=None)` | `ReplyGate(InstanceBinding, mode, IClaimJournal?)` (`ArgumentException("unknown reply mode")`) |
| `.decide(sender_id, conversation_id, proposed_text, *, manager_name, action_id, attempt_id, first_in_conversation)` | `Decide(senderId, conversationId, proposedText, managerName, actionId, attemptId, firstInConversation)` -> `ReplyDecision(Send, Text, Reason, Claim)` |
| `._approved(...)`, `.settle(claim, state, status_code)` | private `Approved`, `Settle` |

Reasons are Python's strings. Approve mode loads the `reply` call through Guard's `IClaimJournal`
(`LedgerClaimJournal.ReplyCallKey`), checks the account and the approver (`PyNode.Is(claim.ApprovedBy, principal)`),
compares the call with `{"to": sender, "text": text}` by `PyJson.PyEquals`, marks it dispatched, and the caller settles
it after sending.

### statesync.py

| Python | C# |
| --- | --- |
| `BUNDLE`, `MARKER` | `StateSync.Bundle`, `StateSync.Marker` |
| `SyncError` | `SyncException` (public: the Host's Azure store throws it too) |
| `container_name(account)` | `StateSync.ContainerName(account)` (`margo-` + 40 hex) |
| `StateSync(database, store, *, account, preferences, renew_seconds=20, prefix="")` | `StateSync(database, ILeaseStore, account, preferences, TimeSpan? renewInterval, prefix)` |
| `.run(work, now=None)` -> `{"result", "restored"}` | `RunAsync<T>(Func<CancellationToken, Task<T>>, DateTimeOffset? now, CancellationToken)` -> `StateSyncOutcome<T>(Result, Restored)` |
| `_pack`, `_install`, `_discard_local`, `_check_db`, `_local_etag`, `_set_local_etag`, `_renew` | internal `Pack`, `Install`, `DiscardLocal`, `CheckDb`; private `LocalETag`, `SetLocalETag`, `RenewAsync` |
| the store (`lease(name)` context manager with `read`/`write`/`renew`, `put(name, bytes)`) | `ILeaseStore` (`AcquireAsync`, `PutAsync`) and `IStateLease` (`ReadAsync`, `WriteAsync`, `RenewAsync`, `DisposeAsync` = release) |
| the tests' `FakeLeaseStore` | `InMemoryLeaseStore` (public, for tests and local development) |

Per turn, as in Python: take the exclusive lease (renewed every interval while the turn runs); read the shared bundle;
none (or empty) discards the local database, its sidecars, the preferences and the marker; a different ETag than the
marker installs the bundle (zip with `manifest.json`, `margo.sqlite3`, optional `preferences.md`; manifest account and
database hashes checked; the database written to a private staging file, fsynced, checked with `PRAGMA quick_check`,
`margo_meta` and its account, sidecars removed, atomically renamed; preferences replaced or removed) and records the
ETag; run the work; a failed renewal is `SyncException` and nothing is saved; if the database exists, pack an
online-backup snapshot (checked the same way), write it under the lease, record the new ETag, and put a daily copy
`daily/YYYY-MM-DD.zip` (a failure there is ignored); on any failure the marker is removed so the next turn reinstalls the
shared state; the lease is always released (a failed release is ignored: it expires). The manifest is
`json.dumps({"account_sha256", "database_sha256", "taken_at": now.isoformat(timespec="seconds"), "format": 1}, sort_keys=True)`.

No SQLite write transaction is held across a network or model call anywhere in this project: the lease is a Blob
lease, the snapshot is a read (`BackupDatabase`), the office queue's ledger calls are each their own transaction and
the ledger is closed before the reply gate runs, and the manager turn closes its ledger before the engine starts.

## Deliberate deviations

1. **Typed event.** `InboundEvent` has nullable string properties. A missing key in Python's dict raised `KeyError`;
   here it is `null`. Where Python raised `KeyError` for a missing `agent_identity_id`/`agent_user_id` (status
   `manager_lookup_failed`), a null is refused by the binding check (`invalid_binding`, as Python's `None` is). A null
   `conversation_id` in a manager turn throws `PyTypeError` (`error`, as Python's `str + None`); a null `activity_id`
   from anyone else fails in the ledger (`error`, as Python's `KeyError` or `None`). Non-string values cannot occur.
2. **Two recorders and a logger.** Python's single `recorder` received guard and state receipts; they are different
   types here (`GuardRecorder`, `StateRecorder`). The `margo.autopilot` logger is an `ILogger` (the project references
   the ASP.NET Core shared framework for `Microsoft.Extensions.Logging` only; no new package version).
3. **Asynchronous lease store with cancellation.** `ILeaseStore`/`IStateLease` are async; disposing the lease is
   `__exit__`. Canceling `HandleAsync`'s token throws `OperationCanceledException` (Python has no cancellation); a
   canceled turn saves nothing and its marker is removed. A token getter that throws counts as no token, except for
   that cancellation.
4. **Zip and SQLite libraries.** Bundles are written with `System.IO.Compression` (deflate) and read back by
   `zipfile`; Python bundles are read here (both directions are tested against the Python `StateSync`). Every entry
   read is checked against its CRC-32 as `zipfile` checks it (`ZipArchive` does not; `StateSync.Crc32`), so a corrupt
   entry, including `preferences.md` and the manifest that no hash covers, is "state bundle is unreadable" as in
   Python. Any `InvalidDataException` while reading a bundle (not a zip, bad CRC, corrupt deflate data) is "state
   bundle is unreadable"; Python's `zlib.error` for corrupt deflate data escaped as a plain error (`error` rather than
   `state_unsafe`). `ZipArchive` is stricter than `zipfile` in ways that only fail closed, never install more: it
   refuses data prepended to the archive and entries compressed with bzip2 or LZMA (Python accepts all three, but its
   `_pack` writes none of them), and an encrypted entry is "state bundle is unreadable" here where `zipfile` raised a
   plain `RuntimeError` (`error`). It does not compare an entry's local header name with the central directory as
   `zipfile` does; that only matters for a hand-made archive, whose content is still checked by the manifest hashes
   and the database checks. A manifest that is not an object raises `PyAttributeError`, and a
   staged file SQLite cannot read raises `SqliteException`, as Python's `AttributeError`/`sqlite3.DatabaseError`
   escape (`error`). Snapshots use Microsoft.Data.Sqlite's `BackupDatabase` (no pooling), 10 s busy timeout on the
   source as in Python.
5. **`now`** is a `DateTimeOffset` (always aware); Python also accepted a naive `datetime`. Default: State.Core's
   `PyRuntime.UtcNow()`.
6. **Command patterns.** Python's `re` patterns are matched by hand (`ManagerCommands`) so that `\s` is
   `str.isspace()` and `IGNORECASE` includes CPython's extras (KELVIN SIGN, LONG S, dotted/dotless I) from State.Core's
   tables; 24 inputs are compared with Python's results in `TurnSupportTests`.
7. **Display names that are not text.** Python kept a truthy non-string `displayName` (the reply gate then refused to
   name it); here it is `null`, with the same gate outcome ("manager display name unavailable").
8. **`ReplyGate.Settle` without a journal** throws `InvalidOperationException` (Python: `AttributeError`).
9. **Threads.** Python opens a ledger on the thread that uses it (`asyncio.to_thread`); here SQLite work runs in
   `Task.Run` and each ledger is opened, used and disposed within one call (`OfficeReader` per read). State.Core's SQLite
   connections are not thread-affine, but none is shared between concurrent calls. `_conversations` and
   `_initialised` are concurrent dictionaries; the acknowledgment set is locked.
10. **The `margo-state` command** comes from Engine's `StateCommands` (the C# CLI by default, or
    `OrchestratorOptions.StateCliCommand`), not `scripts_dir`.
11. **Test seam.** `Orchestrator.TurnGuardObserver` (internal) sees each manager turn's guard, where the Python test
    replaced `engine.run` with a spy.

12. **The conversation is carried here, in memory, and bounded (Nov 23, 2026).** Python kept a response ID per
    conversation and the service kept the conversation (see Engine's PORTING.md, deviation 13). `ConversationStore`
    keeps each conversation's items (`EngineResult.History`, already trimmed to the engine's budget) for the next
    turn: dropped after `OrchestratorOptions.ConversationIdle` (30 minutes) without use, at most `MaxConversations`
    (200, least recently used first), gone when the process stops. A turn's history is committed only after
    `StateSync` saved the turn (Python advanced the chain before the upload, so after a failed upload the model
    "remembered" writes that had been rolled back). A failed turn keeps the previous history, so the next message
    works; when the service refused the request itself (4xx other than 408/429) the carried conversation is dropped,
    since it may be what was refused. The engine's `prompt_cache_key` is `sha256(account)[:32]`. One information line
    per model turn: `turn usage input=N cached=N output=N reasoning=N rounds=N tool_calls=N requests=N
    history_turns=N` (counts only).
13. **Redelivered manager activities (Nov 23, 2026).** A manager activity whose `ActivityId` was already taken up for
    the account is dropped before the lease and the engine: status `duplicate`, no reply, an information line. The
    record (`RecentActivities`) is in memory, the newest `RecentActivityLimit` (256) IDs per account; a turn that
    fails or is canceled releases its ID so a redelivery may run. It does not span containers or restarts. Other
    people's messages are not checked here: the ledger already records them idempotently by ID.
14. **One turn of an account at a time, and busy is not unsafe (Nov 23, 2026).** Turns of one account wait for one
    another on an in-process gate in front of the lease (the Azure store gives up after 120 s, which a long turn
    exceeds). A lease that could not be taken (`SyncException.LeaseNotAcquired`, set by `StateSync` around
    `AcquireAsync`) is status `busy` with the notice `Orchestrator.StateBusy` to the manager; Python's
    `STATE_UNSAFE` ("I couldn't load my records safely") stays for state that was read and refused, or not saved.
    Queuing someone else's message is tried again after a `SyncException` (`IntakeRetryDelays`, default 2 s then
    10 s; the record is idempotent); when it is still not queued the status is `busy`/`state_unsafe` and an error line
    says so without the message. A manager turn is never repeated here.
15. **State is initialized again when the local copy changed (Nov 23, 2026).** `StateSync.LocalStateReplaced` is
    called when the local copy was installed from the shared bundle or discarded; `StateSyncFor` uses it to clear
    `_initialised` for the account, so the two idempotent `init` commands run again (Python, and the port until now,
    skipped them for the life of the process, after which memory and task commands failed until a restart).
16. **A turn that changes nothing uploads nothing (Nov 23, 2026).** After the work, the online-backup snapshot and the
    preferences are hashed (`StateSync.ContentHash`); when the hash equals `.synced-content` (written when the bundle
    was installed or uploaded) and the ETag marker stands, the integrity check, the zip and the upload are skipped.
    An online backup of an unchanged database is byte-identical (tests cover both an uploader and an installer).
    A daily copy is written from a sandbox once per UTC day (`.daily-copy`), on the day's first turn whether it
    changed anything or not, so it holds the state at that turn, not at the day's last. `IStateLease.
    ReadIfChangedAsync(knownETag)` lets a store skip the download when the ETag still stands (default: read, and the
    ETag is compared here); `InMemoryLeaseStore` implements it. Markers are removed with the ETag marker on a failed
    turn. The bundle and manifest formats are unchanged.
17. **The office queue against floods and odd names (Nov 23, 2026).** The sender's display name is cleaned before it
    is stored or shown (`OfficeQueue.CleanSenderName`: control, format, private-use and unassigned characters and
    line breaks become spaces, double quotes single, white space collapsed, at most 80 code points); the item title
    is `Request to the office from "<name>" (unverified sender name)` (Python: the raw name, unquoted). With
    `OrchestratorOptions.SenderDailyLimit` (20; the manager's own mail is exempt) a sender's messages beyond the
    limit in one UTC day are counted on a per-sender-and-day counter source (`office-intake`/`sender-day`, one
    indexed lookup, the revision is the count, which stops 100 past the limit) and not queued: status `rate_limited`,
    never acknowledged. The engine's read is `OfficeQueue.PendingPage`: `requests` (no sender takes more than 3
    places while others wait, places dealt one per sender in turn, then listed oldest first, each still carrying
    the trust label, `more_from_sender` where collapsed), `total`, `shown`, `senders`, and `not_queued_today`.
    `OfficeQueue.Pending(limit)` is Python's (oldest first, no counts) and `OfficeQueue(ledger)` has no limit.
18. **Replies load nothing by themselves (Nov 23, 2026).** The model's reply to the manager passes
    `ReplyText.Neutralise` before it leaves: Markdown images become their alternative text, `<img>` its `alt`, and
    the opening `<` of other self-loading HTML tags (`iframe`, `video`, `script`, ...) is written `&lt;`. Links are
    kept. Fixed notices are not model text and are not touched.
19. **Daily copies expire (Nov 23, 2026).** After the day's copy is written, copies older than
    `StateSync.DailyRetentionDays` (default 30; 0 keeps all; Host: `MARGO_STATE_DAILY_RETENTION_DAYS`) are deleted
    through `ILeaseStore.DeleteBeforeAsync`, whose default deletes nothing. Python kept every daily copy, so what the
    manager had Margo forget stayed readable in them for ever. `OrchestratorOptions.FileHosts` is passed to the guard.

## Not ported here

- **The Azure Blob lease store** (`host/azure_store.py`) and the host wiring (`host/app.py`) belong to
  `Margo.Cloud.Host`; see request 2.
- **`OfficeQueue.record` patched to fail** (`test_a_failed_turn_is_reported_to_the_manager_not_silent`): C# cannot
  patch the method; the test makes the ledger refuse the record instead (a message without an ID), which takes the same
  path (`error`, no reply, logged).
- **`test_seen_before_is_per_sender_and_conversation_without_a_scan`** patches `Ledger.list` to fail; the port checks
  that the marker source exists and that `SeenBefore` uses `FindSource` (by reading the code: one call, no `List`).

## Requests to other components

1. **`memory_state.py` in `margo-state`** (`Margo.Cloud.State.MemoryCommands`). Until the C# CLI implements it,
   `StateCommands.InitialiseAsync` fails and every manager turn on the C# CLI alone ends with `TURN_FAILED`/`error`
   (fails closed; `Without_memory_state_in_the_cli_a_manager_turn_fails_closed` asserts it and flips to "answered"
   once it lands). The tests run manager turns with a shell shim (`StateCli` in the tests) that sends only
   `memory_state.py` to the Python helper (`skills/chief-of-staff/scripts/memory_state.py`, the specification) against
   the same state directory; every other script runs in the C# CLI. The shim is used only while the C# CLI lacks the
   script.
2. **`Margo.Cloud.Host`:** implement `ILeaseStore` on Azure Blob Storage as `azure_store.py` does (one store per
   container, reused; container created on first use and again after a 404; the lease blob bootstrapped empty, a 412
   on that create ignored; 60 s leases; wait up to 120 s on 409, else `SyncException("instance state is busy or
   unavailable")`; `SyncException("could not read instance state")` / `("could not save instance state; the lease may
   have been lost")`; a missing blob reads as `(null, null)`; release errors ignored); build `InboundEvent` and the
   token getter from the activity; pass `loggerFactory.CreateLogger("margo.autopilot")`, the receipt logger as both
   recorders, `MARGO_STATE_CONTAINER`, `MARGO_INSTANCE_KEY`-based voice URL and the instance. The class is
   `Margo.Cloud.Orchestrator.Orchestrator`: outside this namespace, name it fully (the namespace has the same name).
3. **`Margo.Cloud.Voice`** can reuse `OfficeReader` and `InstanceLedger.OpenLedger` as `voice/server.py` does.
4. **`Margo.Cloud.State.Tests`:** done on the base branch (96fb6a0, merged into the review branch): the in-suite
   parity wrapper now runs only with `MARGO_RUN_PARITY_IN_TESTS=1`, and `state_parity.py --check` is its own gate.

5. **`Margo.Cloud.Host` (Nov 23, 2026):** (a) wire `OrchestratorOptions` from settings where an operator may want
   them (suggested: `MARGO_CONVERSATION_IDLE_MINUTES` = `30`, `MARGO_MAX_CONVERSATIONS` = `200`,
   `MARGO_OFFICE_SENDER_DAILY_LIMIT` = `20`); the defaults apply until then. (b) `AzureBlobLeaseStore`'s lease can
   implement `IStateLease.ReadIfChangedAsync` with `If-None-Match` and answer `(null, knownETag, true)` on 304, which
   saves the bundle download on every turn; the default implementation keeps today's behavior. (c) Statuses
   `duplicate`, `busy` and `rate_limited` are new; `busy` or `state_unsafe` for someone else's message means it was
   not queued, and answering the platform with a retryable status would let it be redelivered (the record is
   idempotent). (d) `InboundEvent.ActivityId` must stay the platform's stable activity ID for Teams messages
   (`ActivityClassifier.StableIds` does this today): the duplicate check depends on it. (e) The Host sends replies as
   Markdown; `ReplyText.Neutralise` covers the model's reply only.
6. **`Margo.Cloud.Voice` (Nov 23, 2026):** its turns take the state lease through `StateSyncFor` but not the
   orchestrator's per-account gate, so a voice tool call can still meet a held lease while a long chat turn runs
   (the store's 120 s wait applies). `OfficeReader.PendingAsync` now returns the page object (the engine's
   `DispatchAsync` passes it on).

## Approval cards (Nov 23, 2026)

New, no Python equivalent (Python's hosted runtime never executed approved writes):

- `TurnApprovals` implements the engine's `IApprovalRequests` for a manager turn: `request_approval` checks that the
  ledger action is `ready`, carries `payload.workiq {tool, arguments}` and `target.on_data_of`, and passes the guard's
  `PreviewWrite`; then queues an `ApprovalCard` (at most five a turn). `TurnReply.Cards` carries them to the host.
- `InboundEvent.Decision` (a `CardDecision`) is the manager's tap. Only the manager in their one-to-one chat decides
  (`decision_refused` otherwise, nothing recorded). Inside the state lease, `CardDecisions.DecideAsync` checks the
  ledger's current revision and hash, then rejects (`Disposition dismissed`) or approves: `Approve` with evidence
  `host-interaction:teams-card/{activity}` and the manager as actor (ten minutes), `Begin` with the approved snapshot's
  fingerprint and sources (no new read of the target), and one guarded call carrying the claim. A refusal before
  dispatch finishes the attempt as `failed` with `definitive_no_effect`; an unknown outcome is left for reconciliation
  and never retried. `TurnReply.Decided` carries the card's outcome; the status is `decided`.
- `TurnReply` compares its cards by value.

## Documents (Nov 25, 2026)

`TurnDocuments` implements the engine's `IDocuments` for a manager turn, on a guard of its own with
`AllowsOwnDocuments`: create the document (`generate_artifact`), read its drive item through
`/shares/u!{url}/driveItem`, and share it with the manager (`invite`, write role, sign-in required, notification
sent). At most three documents a turn. An unclear creation, or one without a returned link, is `unknown` and nothing
else runs; a failed lookup or share is `partial` with the link. Never retried. Tests: `DocumentTests`.

## Card context (Nov 25, 2026)

`TurnApprovals` reads the existing item a proposed call names only by ID (the email being answered or forwarded, the
meeting being changed, canceled or deleted, the chat or channel, the shared file) with one `fetch` on the turn's guard,
and attaches it to the card as `CardFact`s (`CardContext`). A failed read attaches `CardContext.NotFound` rather than
blocking the card. `CardDecisions` reports outcomes in plain words (`Done(kind)`, `PlainReason(status)`); the technical
reason stays in the guard's record. Tests: `ApprovalTests`.

## Tests and evidence

`cloud/tests/Margo.Cloud.Orchestrator.Tests` (119 test cases), a fake model, a fake Work IQ directory transport
behind the real `WorkIQGuard`, `InMemoryLeaseStore`, real temporary state, the real engine and the real `margo-state`
CLI (referenced by the test project, so `margo-state.dll` sits next to the tests; see request 1 for `memory_state.py`):

- `OrchestratorTests`: every `OrchestratorTests` test of the former Python runtime tests (all 18 Python tests, the
  group-chat one as a 3-case theory and the lookup failures as a 4-case theory), including the instance-mode
  (`An_instance_container_serves_only_its_own_instance`) and voice-link tests; plus a throwing token getter, invalid
  bindings, a misconfigured transport, unsafe state, initialization failure, initialization once per account,
  conversation continuity, the round limit (`stopped`), the setting written to private preferences, and state paths.
- `StateSyncTests`: every `StateSyncTests` test (9), plus the bundle and manifest contents and modes, installing once,
  bundles Python would refuse (not a zip, missing entries, bad JSON, hash mismatch, a forged manifest over another
  account's database), entries that fail their CRC-32 (preferences and manifest), bundles exchanged with the Python
  `StateSync` in both directions (until the cutover; since then a bundle the Python service packed,
  `Parity/python_state_bundle.zip`, installs here), preferences removed with the bundle, a failed daily
  copy, and the lease always released.
- `OfficeTests`: the three `LedgerBackedTests` office tests, plus the recorded evidence and marker, pending order and
  limit, and a record without an ID.
- `ReplyTests`: `ReplyPolicyTests` of the former Python guard tests (4) and the two `test_reply_gate_*` tests against
  the real approval journal, plus 9 policy texts compared with Python's results and the gate's reasons.
- `TurnSupportTests`: `TurnTokens`, `_manager_from` (15 results, 13 of them checked against Python's output), the commands (24 texts),
  `set_reply_mode` (4 files compared with Python's output), and every fixed text and limit compared with the Python
  modules (recorded in `Parity/orchestrator_constants.json` at the cutover).
- `DifferentialTests`: 1,800 seeded generated cases answered by the Python helpers (recorded in `Parity/orchestrator_answers.json` at the cutover)
  and by the port, compared exactly: `load_reply_policy`, the two command patterns, `set_reply_mode`, `_manager_from`,
  the office excerpt and conversation key, and `ReplyGate.decide` sequences in `none` and `acknowledge` modes.

Verification at the original port: this project 116 passed; the full solution run had one failure,
the in-suite parity wrapper hitting its 15-minute limit (request 4, since resolved on the base branch).

Verification after the review (base branch merged): `dotnet build cloud/Margo.Cloud.slnx` 0 warnings, 0 errors;
`dotnet test --solution Margo.Cloud.slnx` 5266 total, 5261 passed, 0 failed, 5 skipped (Engine's four, and the
parity wrapper, which now runs only on request); `python3 tools/state_parity.py --check` 182 of 182 scenarios passed (15 min 54 s); `python3 -m unittest discover -s tests -p 'test_*.py'` 520 OK (4 skipped); `./tools/check-clean.sh` clean.

Hardening of Nov 23, 2026 (deviations 12 to 18): `OrchestratorHardeningTests` (the conversation in memory and
`store: false`, a failed turn, a refused request, history committed after the save, the idle time and bounds, the
usage line, redelivered activities, the per-account gate against a store that refuses a held lease, intake retries,
`busy` against `state_unsafe`, initialization after the local copy was discarded or reinstalled, an unchanged turn
uploading nothing, reply sanitizing with 16 texts, a flood counted not queued), six more `StateSyncTests` (no upload
or download without a change, the daily copy once a day, the lease-not-taken flag, the replaced callback) and four more
`OfficeTests` (names, the fair page, the daily limit). Three older tests changed on purpose:
`Conversations_continue_until_a_turn_has_no_response_id` now checks the messages carried instead of
`previous_response_id`; `Unsafe_state_is_reported_to_the_manager_only` became
`A_lease_that_cannot_be_taken_is_busy_not_unsafe_and_told_to_the_manager_only`; and
`Replies_setting_is_written_to_the_private_preferences` gives its second command its own activity ID. No recorded
answer file changed. This project: 171 passed.

Not verified: anything against real Azure Blob Storage, Work IQ, Entra or a model (contract tests with fakes, not model
evaluations). In particular the `store: false` request shape has not been sent to a live Azure OpenAI deployment.

## Review (independent reviewer, on top of the port)

Read against the Python side by side; differential tests added (above); all findings fixed with a failing test first:

1. **CRC-32 not checked when installing a bundle** (`StateSync.cs`, `Read`). `ZipArchive` does not verify an entry's
   CRC-32; `zipfile` does (`BadZipFile`, so `SyncError`). A bundle whose `preferences.md` (not covered by the manifest)
   was corrupted in storage was installed here, silently replacing the manager's `Replies to other people` setting with
   the corrupted text, where Python refuses the bundle and replaces nothing. Fixed: every entry read is checked
   (`An_entry_that_fails_its_checksum_is_refused_as_python_s_zipfile_refuses_it`). The earlier note here claimed a bad
   CRC was already refused; it was not.
2. Not defects, recorded as deviations: `ZipArchive`'s stricter reading (deviation 4).

Checked and found to match: every status and its order; the fixed texts; the command patterns, reply setting and
manager lookup over 18,000 generated cases (one 10x run beyond the committed 1,800); the cross-language bundle format.

## Open questions

1. Python reports corrupt deflate data in a bundle as a plain error (`zlib.error` escapes `_install`); this port
   reports it as `state_unsafe` (deviation 4). Should Python catch `zlib.error` too?
2. A turn with no shared bundle discards a local `preferences.md` before the work runs (as Python does), so a setting
   written by an operator onto local disk is lost unless it arrives through a saved turn. That is the documented
   design; noted because it surprised a test written for this port.

## Cutover

The Python hosted runtime was removed in the Phase 6 cutover. It was the specification of this
port; the C# code is now the implementation of record, and the desktop state helpers in
`skills/chief-of-staff/scripts/` stay the specification of the state commands (`tools/state_parity.py`).

- `TurnSupportTests.Every_fixed_text_and_limit_matches_the_python_modules` reads `Parity/orchestrator_constants.json`,
  the Python modules' values printed just before the cutover.
- `DifferentialTests` reads `Parity/orchestrator_answers.json`: the Python helpers' answers to the 1,800 seeded cases,
  with the SHA-256 of the cases, so a changed generator fails instead of comparing against the wrong answers.
- `StateSyncTests.A_bundle_the_python_service_packed_installs_here` replaces the two-way bundle test: a deployment that
  switches images finds Python-packed bundles in Blob storage, so `Parity/python_state_bundle.zip` (packed by the
  Python `StateSync` from a fictional database) must install here; the other direction has no Python reader left.

## Token refresh and newer card kinds (Nov 25, 2026)

`TurnTokens` takes a refresh delegate (the host's token getter) and implements `IRefreshingTokenProvider`; manager
turns and decisions pass it. `CardContext.KindOf` recognizes Pages, Viva Engage, SharePoint and live-transcript
subscriptions, and `CardDecisions.Done` words their outcomes.

`KnownManager(agentUserId)` returns the manager the last directory lookup named for an agent user (cleared when the
lookup finds none), so the host can decide before a turn whether to sign the manager in.

## The manager channel and observation runs (Nov 25, 2026)

- `TurnManagerChannel` implements the engine's `IManagerChannel`: Teams notes posted in the manager's 1:1 chat (found
  once through `/me/chats` filtered on the manager as a member, then remembered), emails from Margo's mailbox to the
  manager's directory address (`/me/manager` now selects `mail` and `userPrincipalName`), and files shared with the
  manager alone. At most 3 notes, 3 emails and 5 shares a run; never retried. In a chat turn a Teams note is refused
  (the answer is the message).
- Observation runs: after someone else's message is queued and saved (outside the lease and the account gate, so a
  retried save never repeats a note), `ObserveAsync` runs the engine unattended with the message as data, read tools,
  and the manager channel; no state commands or office queue. It reads with Margo's own token only. The manager's own
  emails get a run that answers by email. `Backchannel`, `BackchannelDailyRuns` (40) and `BackchannelCooldown` (10
  minutes per conversation) bound it. Tests: `BackchannelTests`.

## Listening in rooms (Nov 25, 2026)

`ListenAsync(getToken, checkpoints)` (per-instance hosting, backchannel on): looks up the manager, reads with
`RoomReader` through Work IQ `fetch` with Margo's token (`/me/chats` ordered by last message, then each group or
meeting chat with something new; `/me/joinedTeams`, their channels and the channels' messages), each room from its own
`RoomMark` in the listener's `RoomCheckpoints`, following `@odata.nextLink` to the checkpoint (at most 3 pages a room,
8 further pages, 8 rooms with new messages, 3 teams, 6 channels, 39 calls). Keeps messages that are not hers, as plain
text, and runs one unattended observation with the manager channel over all of them (counted against the daily
limit). Only what was read and then observed (or found quiet) moves a checkpoint; a room a pass could not finish
keeps its place (a chat keeps the unread gap and reads it next pass with `createdDateTime lt`), the rooms that waited
longest go first, and the pass is `partial`. The room text is wrapped in a per-run random boundary (`DataBlock`).
Returns a `RoomPass` with counts. Tests: `RoomListeningTests`, `RoomCoverageTests`.

## The manager in a room

Deliberate deviation from Python, which refused every manager message outside the one-to-one chat (`GROUP_REFUSED`).
The manager may talk to Margo in a group or meeting chat or a channel (`conversationType` `groupChat` or `channel`):
the turn runs as a manager turn with its own conversation history, and the model is first told that everyone there
sees the reply and any card, to bring in only what the request needs from the manager's private work, and to send more
private detail with `tell_manager`. The voice link and `/replies` commands stay one-to-one only. The manager's tap on a
card counts in the room it was posted in; nobody else's does anywhere. A conversation of any other or no type is still
refused before any read, with `GroupRefused` reworded to match. In on-behalf-of mode the manager is not asked to sign
in from a room, so reads of the manager's own data there need delegation. Tests:
`Manager_in_a_group_chat_or_channel_is_answered_there_knowing_who_sees_it`,
`Manager_in_a_conversation_Teams_does_not_name_is_refused_before_any_read`,
`Only_the_manager_decides_in_their_chat_or_a_room`, `The_manager_in_a_group_chat_is_answered_in_that_chat`.

## Approval runs once, on what the card showed (Nov 27, 2026)

Deliberate deviations, found in review of the approval path. None changes the state commands or the ledger's schema.

- **The claim is saved before the call leaves.** `StateSync.CheckpointAsync` uploads the leased state in the middle of
  a run; the decision guard's `WorkIQGuard.DispatchCheckpoint` calls it after `MarkDispatched` and before the
  transport. Python (and this port until now) saved only at the end of the turn, so a failed save or a lost container
  reinstalled a bundle in which the sent action was still `ready`, and a second tap sent it again. If the checkpoint
  fails, the attempt is settled as a no-effect failure and nothing is sent.
- **A turn that ran but could not be saved says so** (`SyncException.NotSaved`, `Orchestrator.StateNotSaved`), instead
  of "Nothing was sent", and its activity is not released for redelivery.
- **The target is read again at the tap** (`CardDecisions.DecideAsync`, `newReader`): `CardContext.DescribeAsync` runs
  again and must match the facts the card carried. Changed: the action is dismissed and the card is out of date.
  Unreadable: nothing is used up and the card keeps its buttons. `checked_at` is now the time of that read.
- **A journal or checkpoint failure before dispatch is reported as Margo's own**, not as "Microsoft 365 turned it
  down", and the attempt is ended as unsent where the journal can still be written.
- **`replyAll` is its own card kind** (`ApprovalKind.ReplyAll`), with the recipients read from the email it answers.

Tests: `A_sent_action_is_not_sent_again_when_the_turn_s_state_cannot_be_saved`,
`Nothing_is_sent_when_the_claim_cannot_be_saved_first`, `What_an_approval_acts_on_is_read_again_before_it_runs`,
`An_approval_is_not_used_when_what_it_acts_on_has_changed`, `An_approval_waits_when_what_it_acts_on_cannot_be_read`,
`The_conversation_advances_only_after_the_state_was_saved`.

## Margo acts as herself; runs she was not asked for use her own access (Nov 27, 2026)

Deliberate deviations, by the owner's decision.

- **Own-account writes.** `WorkIQGuard.AllowsOwnWrites` is set on the model's guard in a manager turn in the one-to-one
  chat. The engine then offers Work IQ's write tools and the guard runs an unclaimed write whose intent is `self`, in
  attended mode only, at most `MaxOwnWrites` a turn, and never one whose body names a sender (`from`, `sender`): with
  delegated access to the manager's mailbox that would send as the manager. A write with intent `principal` is refused
  with a pointer to `propose` and `request_approval`. Python (and this port until now) never offered a write tool.
  Not in a room, not in voice, not in observation or listening runs.
- **Own access only.** `WorkIQGuard.OwnAccessOnly` is set on the guards of observation runs and listening passes: intent
  `principal` and any `agentId` are refused there. Under delegation those runs could read the manager's mailbox before.
- **A turn has a time limit** (`OrchestratorOptions.TurnTimeLimit`, 8 minutes). A turn that reaches it answers
  `TurnTimedOut`, and its activity is not run again on redelivery.
- **File links fail closed.** With `MARGO_SHAREPOINT_HOSTS` unset the host passes an empty set, so a file link in a
  question to Copilot is refused instead of accepted for every tenant's SharePoint host.
- **`create_document` passes on the service's own error text** instead of the bare "Work IQ error".

Tests: `In_the_one_to_one_chat_margo_acts_as_herself_with_every_work_iq_tool`,
`Acting_as_herself_never_reaches_the_manager_s_account`,
`In_a_room_the_write_tools_are_not_offered_and_a_call_to_one_is_refused`,
`A_run_someone_else_started_reads_only_with_her_own_access_and_cannot_write`,
`A_turn_that_runs_out_of_time_stops_says_so_and_is_not_run_again`.

## Packaging for other hosts (Dec 7, 2026)

The Teams turn handler (`Orchestrator.cs`, `ManagerChannel.cs`, `Rooms.cs`) moved to
[`Margo.Cloud.Instance`](../Margo.Cloud.Instance/Orchestrator/), namespace unchanged, so this project packages without
Agent 365's instance model. `ReplyGate` and the approval cards take an `IAgentBinding`; an approval records the
binding's `ApproverId` as the actor and a reply claim must carry it (for an `InstanceBinding`, the manager's object ID,
as before).
