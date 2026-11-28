#!/bin/bash
# The .NET mutants of the round-3, round-4 and round-5 code and of the scan worker, each run at the CURRENT HEAD (the tree must be clean). Logs go to artifacts/w2/w2.4/final/mutants/.
# Every mutant is applied by artifacts/w2/w2.4/scripts/mutate.py, which refuses a dirty tree, stamps the log with the HEAD and `git status --porcelain`, restores the file, and says
# KILLED, SURVIVED or INFRA (the mutant did not build, or the filter matched no test).
# usage: artifacts/w2/w2.4/scripts/mutants_dotnet.sh
cd "$(dirname "$0")/../../../.." || exit 1
M=artifacts/w2/w2.4/scripts/mutate.py
O=artifacts/w2/w2.4/final/mutants
AS=src/Portico.Api/Features/Public/Attachments/AttachmentService.cs
RUN=src/Portico.Api/Features/Scanning/ScanRunner.cs
WRK=src/Portico.Api/Features/Scanning/ScanWorker.cs
DOC=src/Portico.Api/Features/Scanning/DocumentEndpoints.cs
CLD=src/Portico.Api/Features/Scanning/ClamdClient.cs
SNF=src/Portico.Api/Features/Public/Attachments/FileSniffer.cs
AS_CHK=src/Portico.Api/Features/Public/Attachments/AttachmentChecker.cs
MIG=db/migrations/011_submit_v2.sql
F=FullyQualifiedName

# ---- rounds 3 and 4 ----
python3 $M $AS '            try { await store.DeleteAsync(session.TenantId, key); }
            catch (Exception e) { log.LogWarning(e, "Could not remove stored attachment {Key} after a failed commit", key); }' '            await Task.CompletedTask; /* MUTANT: the files of a refused commit are not removed */' $O/dotnet-delete-on-rollback-removed.txt "the removal of files after a definitely-refused commit is deleted" dotnet "$F~A_commit_the_database_refuses"
python3 $M $AS 'if (!IsDefiniteRollback(cause)) { _tracked = null; return; }' '/* MUTANT: every failure deletes */' $O/dotnet-lost-commit-deletes.txt "an unknown commit outcome also deletes the files" dotnet "$F~A_commit_whose_outcome_is_not_known"
python3 $M $MIG "  perform pg_advisory_xact_lock(hashtextextended('portico.upload_quota:' || p_tenant::text, 0));" "  -- MUTANT: no advisory lock" $O/dotnet-quota-lock-removed.txt "the per-tenant advisory lock before the quota counts is removed" dotnet "$F~Eight_requests_racing"
python3 $M $RUN '(scope?.Document is null || d.Id == scope.Document) && ledger.MayAttempt(d.Id)' '(scope?.Document is null || d.Id == scope.Document)' $O/dotnet-scan-pause-removed.txt "a failed scan is retried and re-audited on every pass (no pause)" dotnet "$F~audited_once"
python3 $M $RUN 'if (result.Verdict == ScanVerdict.Clean && !string.Equals(sha256, doc.Checksum, StringComparison.OrdinalIgnoreCase))' 'if (false)' $O/dotnet-checksum-compare-removed.txt "the SHA-256 of what clamd scanned is no longer compared with the checksum stored at upload" dotnet "$F~A_file_that_is_not_the_file|$F~A_document_with_no_stored_checksum"
python3 $M $CLD 'return new ScanResult(ScanVerdict.Failed, $"unreachable: {e.GetType().Name}: {e.Message}");' 'return new ScanResult(ScanVerdict.Clean, "MUTANT");' $O/dotnet-clamd-error-is-clean.txt "a clamd that cannot be reached is treated as CLEAN" dotnet "$F~Clamd_unreachable|$F~When_clamd_is_down"
python3 $M $MIG "  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  if v_tenant is null then" "  if v_tenant is null then" $O/dotnet-session-user-check-removed.txt "set_document_scan_status no longer checks that the session user is the scanner" dotnet "$F~A_login_that_may_execute_the_function"
python3 $M $RUN '        detail.StartsWith("checksum_mismatch", StringComparison.Ordinal) || detail.StartsWith("size_exceeded", StringComparison.Ordinal)
        || detail.StartsWith("storage_key_invalid", StringComparison.Ordinal);' '        true;' $O/dotnet-every-failure-gives-up.txt "an outage counts toward giving up like a deterministic failure" dotnet "$F~A_clamd_outage_never_gives_up|$F~Only_deterministic"
python3 $M src/Portico.Api/Features/Public/Attachments/ZipCentralDirectory.cs 'if (thisDisk != 0 || startDisk != 0 || onThisDisk != declared) return false;' '/* MUTANT */' $O/dotnet-zip-disk-fields-unchecked.txt "the ZIP walk no longer requires one disk" dotnet "$F~Round4SecurityTests"
python3 $M src/Portico.Api/Features/Public/Attachments/ZipCentralDirectory.cs 'if (i >= LocatorSize && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i - LocatorSize)) == Zip64LocatorSignature) return false;' '/* MUTANT */' $O/dotnet-zip64-locator-unchecked.txt "the ZIP walk no longer rejects a zip64 locator before the end record" dotnet "$F~Round4SecurityTests"
python3 $M $AS 'IsLockTimeout(e) ? "lock_timeout" : IsUploadQuota(e) ?' 'IsUploadQuota(e) ?' $O/dotnet-lock-timeout-is-a-500.txt "a lock timeout is not the visitor's try-again-later (a 500)" dotnet "$F~Round4QuotaTests"
python3 $M src/Portico.Api/Web/PublicIntakePipeline.cs 'if (mayCarryBody || context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))' 'if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))' $O/dotnet-h2-body-unwrapped.txt "a body with no declared length is not under the deadline" dotnet "$F~BodyDeadlineTests"
python3 $M $SNF 'if (reader.NamespaceURI.Length != 0 || reader.Prefix.Length != 0)' 'if (false)' $O/dotnet-docx-namespaced-attribute-read.txt "a namespaced attribute is read as the relationship's own" dotnet "$F~Round4DocxTests"

# ---- round 5, blockers 2 and 3 ----
# 2: the clamd-down worker test asserts the `unreachable` detail on the audit row, and a clamd error that is read as clean AND no checksum compare (the two guards at once) is red.
python3 $M $CLD 'return new ScanResult(ScanVerdict.Failed, $"unreachable: {e.GetType().Name}: {e.Message}");' 'return new ScanResult(ScanVerdict.Failed, $"scan failed: {e.GetType().Name}: {e.Message}");' $O/dotnet-unreachable-detail-changed.txt "the audit detail of a clamd that cannot be reached no longer says unreachable" dotnet "$F~When_clamd_is_down"
python3 $M $CLD 'return new ScanResult(ScanVerdict.Failed, $"unreachable: {e.GetType().Name}: {e.Message}");' 'return new ScanResult(ScanVerdict.Clean, "MUTANT");' $O/dotnet-combined-clamd-error-clean-and-no-checksum-compare.txt "COMBINED: a clamd error is read as clean AND the checksum compare is removed (both guards at once)" dotnet "$F~When_clamd_is_down|$F~Clamd_unreachable|$F~A_file_that_is_not_the_file" --also $RUN 'if (result.Verdict == ScanVerdict.Clean && !string.Equals(sha256, doc.Checksum, StringComparison.OrdinalIgnoreCase))' 'if (false)'
# 3: Q4 and Q10 of the SQL mutants, run as dotnet mutants through the page flow (Round4QuotaTests: 50 real submissions, then the 51st).
python3 $M $MIG "  where u.tenant_id = p_tenant and u.created_at > now() - interval '24 hours';" "  where u.tenant_id = p_tenant and u.consumed_at is null and u.created_at > now() - interval '24 hours';" $O/dotnet-q4-quota-counts-unconsumed-only.txt "Q4: the quota counts only UNCONSUMED intents (every real submission consumes its own), so the 51st is let through" dotnet "$F~Round4QuotaTests"
python3 $M $MIG "coalesce(sum(u.max_bytes)      filter (where p_ip_hash is not null and u.ip_hash = p_ip_hash), 0)" "coalesce(sum(u.max_bytes)      filter (where p_ip_hash is not null and u.ip_hash = p_ip_hash and u.created_at > now() - interval '1 hour'), 0)" $O/dotnet-q10-source-bytes-last-hour-only.txt "Q10 (on Round4QuotaTests, which does not cover bytes): the per-source BYTES count only the last hour" dotnet "$F~Round4QuotaTests"
python3 $M $MIG "coalesce(sum(u.max_bytes)      filter (where p_ip_hash is not null and u.ip_hash = p_ip_hash), 0)" "coalesce(sum(u.max_bytes)      filter (where p_ip_hash is not null and u.ip_hash = p_ip_hash and u.created_at > now() - interval '1 hour'), 0)" $O/dotnet-q10-source-bytes-last-hour-only-round5.txt "Q10 on the suite that covers the byte window (Round5QuotaTests: 200 MiB from two hours ago still fill it)" dotnet "$F~Round5QuotaTests"

# ---- round 5, item 7: the order of staging and asking for the first intent ----
python3 $M $AS '            foreach (var file in files)
            {
                await using var content = file.Open();
                var one = await store.StageAsync(content, ct);
                staged.Add(one);
                if (one.Length != file.Length) throw new InvalidDataException("The file changed while it was being received.");
            }' '            foreach (var file in files) staged.Add(default(StagedFile)!);   // MUTANT: nothing is staged yet' $O/dotnet-stage-after-intent.txt "files are staged AFTER the tenant lock is taken by the first intent, not before it" dotnet "$F~Every_file_of_a_request_is_on_disk_before_its_first_intent" --also $AS '                var one = staged[next];' '                await using var content = file.Open(); var one = await store.StageAsync(content, ct); staged[next] = one;   // MUTANT: staged after the intent is asked for'

# ---- round 5, item 4: honest 429s, the log and the audit row, the unknown source ----
python3 $M $AS 'var ipHash = IpHasher.Hash(ipSecret.Value, session.TenantId, clientIp ?? "unknown");' 'var ipHash = clientIp is null ? null : IpHasher.Hash(ipSecret.Value, session.TenantId, clientIp);' $O/dotnet-null-ip-is-unlimited.txt "a request with no client address is exempt from the per-source caps again" dotnet "$F~A_request_with_no_client_address"
python3 $M $AS 'if (!refusals.ShouldAudit(session.TenantId, ipHash, reason)) return;' 'if (true) return;   // MUTANT: a refusal is never audited' $O/dotnet-refusal-not-audited.txt "a quota refusal writes no audit row" dotnet "$F~A_count_cap_refusal_says_an_hour"
python3 $M $AS 'if (!refusals.ShouldAudit(session.TenantId, ipHash, reason)) return;' '/* MUTANT: every refusal is audited */' $O/dotnet-refusal-audited-every-time.txt "every refusal of a flood writes an audit row (no once-per-window limit)" dotnet "$F~A_count_cap_refusal_says_an_hour"
python3 $M $AS 'log.LogWarning("Upload refused ({Reason}) for tenant {Tenant}, source {Source}", reason, session.TenantId, ipHash);' '/* MUTANT: no log line */' $O/dotnet-refusal-not-logged.txt "a quota refusal is not logged" dotnet "$F~A_count_cap_refusal_says_an_hour"
python3 $M $AS 'Reason.EndsWith("_24h", StringComparison.Ordinal) ? TimeSpan.FromHours(24) :' '' $O/dotnet-retry-after-always-an-hour.txt "Retry-After says an hour even for a cap that looks back a day" dotnet "$F~A_byte_cap_refusal_says_tomorrow"

# ---- round 5, item 5: scanner availability ----
python3 $M $RUN '        if (clean + infected > 0)' '        if (false)' $O/dotnet-timeouts-never-skip.txt "a document that times out three passes running is never given up on" dotnet "$F~A_document_that_times_out_three_passes_running"
python3 $M $RUN '        if (clean + infected > 0)' '        if (true)' $O/dotnet-timeouts-skip-even-when-the-daemon-hangs.txt "a document is given up on after three timeouts even when NOTHING else scanned (the daemon is the problem)" dotnet "$F~When_the_whole_daemon_hangs"
python3 $M $RUN 'budget.CancelAfter(TimeSpan.FromSeconds(DocumentSeconds));' '/* MUTANT: no time budget */' $O/dotnet-no-document-budget.txt "a document has no time budget of its own" dotnet "$F~One_document_gets_a_time_budget"
python3 $M $RUN 'if (tenants.Count > 1) { var start' 'if (false) { var start' $O/dotnet-no-tenant-rotation.txt "tenants are not rotated: the first one uses up every pass" dotnet "$F~Tenants_take_turns"
python3 $M $RUN 'if (kind == FailureKind.Missing && (counts.Missing >= ScanFailureLedger.MissingGiveUpAfter' 'if (false && (counts.Missing >= ScanFailureLedger.MissingGiveUpAfter' $O/dotnet-missing-never-gives-up.txt "a missing file is retried for ever" dotnet "$F~A_missing_file_is_skipped_after_five"
python3 $M $RUN '|| (counts.Missing >= ScanFailureLedger.MissingGiveUpAfterWhenOld && DateTime.UtcNow - doc.UploadedAt > ScanFailureLedger.OldDocument)))' '|| false))' $O/dotnet-old-missing-not-sooner.txt "a missing file of a document over a day old gets no earlier give-up" dotnet "$F~A_missing_file_of_a_document_more_than_a_day_old"
python3 $M $WRK 'public static readonly TimeSpan MinPassGap = TimeSpan.FromSeconds(2);' 'public static readonly TimeSpan MinPassGap = TimeSpan.Zero;' $O/dotnet-no-pass-gap.txt "wakes are not coalesced: a pass can start the moment another ends" dotnet "$F~Wakes_cannot_start_passes_closer_together"

# ---- round 5, item 10: the download ----
python3 $M src/Portico.Api/Features/Staff/AttachmentDocumentSource.cs 'if (!string.Equals(actual, record.Checksum, StringComparison.OrdinalIgnoreCase)) return Refuse(record, "it does not match the checksum stored at upload (or none was stored, so it cannot be shown to be the file that was uploaded)");' '/* MUTANT: the hash is not compared */' $O/dotnet-download-checksum-recheck-removed.txt "a clean file changed on disk after its scan is served" dotnet "$F~A_clean_file_whose_bytes_no_longer_match"
python3 $M $DOC 'FileNames.Sanitize(stored).Select' 'stored.Select' $O/dotnet-download-name-unsanitized.txt "the download name is the stored name, not the sanitized one" dotnet "$F~The_download_name_is_the_sanitized"

# ---- round 5, item 8: docx and ZIP ----
python3 $M $SNF 'if (ContainsDdeField(text)) return false;' '/* MUTANT: DDE fields are not looked for */' $O/dotnet-docx-dde-not-refused.txt "a DDE field instruction is accepted" dotnet "$F~A_dynamic_data_exchange_field_is_refused"
python3 $M $SNF 'if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count) return false;' '/* MUTANT */' $O/dotnet-docx-duplicate-entry-names-accepted.txt "two zip entries with one name are accepted" dotnet "$F~Two_entries_with_one_name"
python3 $M $SNF 'if (zip.Entries.Count != declared) return false;' '/* MUTANT */' $O/dotnet-zip-entry-count-not-rechecked.txt "the entry count of the built ZipArchive is not compared with the declared one" dotnet "$F~Round5DocxTests|$F~ZipCentralDirectoryWalkTests|$F~AttachmentRound1Tests" --equivalent "no input reaches the recheck: ZipArchive itself throws InvalidDataException (NumEntriesWrong) for a directory whose entry count differs from its end record, before the caller sees an entry; pinned by Round5DocxTests.The_framework_itself_refuses_a_directory_with_a_different_number_of_entries_than_its_end_record_declares"
python3 $M $SNF '"aFChunk", "subDocument", "externalLink", "activeXControlBinary",' '"subDocument", "externalLink", "activeXControlBinary",' $O/dotnet-docx-afchunk-allowed.txt "an aFChunk relationship is accepted" dotnet "$F~A_relationship_that_pulls_in_another_document"
python3 $M $SNF '"aFChunk", "subDocument", "externalLink", "activeXControlBinary",' '"aFChunk", "externalLink", "activeXControlBinary",' $O/dotnet-docx-subdocument-allowed.txt "a subDocument relationship is accepted" dotnet "$F~A_relationship_that_pulls_in_another_document"
python3 $M $SNF '"aFChunk", "subDocument", "externalLink", "activeXControlBinary",' '"aFChunk", "subDocument", "activeXControlBinary",' $O/dotnet-docx-externallink-allowed.txt "an externalLink relationship is accepted" dotnet "$F~A_relationship_that_pulls_in_another_document"
python3 $M $SNF '"aFChunk", "subDocument", "externalLink", "activeXControlBinary",' '"aFChunk", "subDocument", "externalLink",' $O/dotnet-docx-activexbinary-allowed.txt "an activeXControlBinary relationship is accepted" dotnet "$F~A_relationship_that_pulls_in_another_document"

# ---- gap 22 (the connection is not held while an upload arrives or is written) and the two startup guards ----
IN=src/Portico.Api/Web/PublicIntakePipeline.cs
RDB=src/Portico.Api/Infrastructure/Db/RequestDb.cs
WSV=src/Portico.Api/Web/WebServices.cs
SU="$F~SlowUploadConnectionTests"
# a connection and transaction are opened for every POST as soon as the request arrives, before anything has read the body (the design the review feared)
python3 $M $IN 'app.UseRequestTimeouts();' 'app.UseRequestTimeouts(); app.Use(async (ctx, nxt) => { if (ctx.Request.Method == "POST") await ctx.RequestServices.GetRequiredService<Portico.Api.Infrastructure.Db.RequestDb>().BeginAsync(ctx.RequestServices.GetRequiredService<Npgsql.NpgsqlDataSource>(), ctx.RequestAborted); await nxt(); });   // MUTANT: the connection is opened first' $O/dotnet-g22-connection-opened-before-the-body.txt "gap 22: a connection is opened for every POST before its body is read" dotnet "$SU"
# the files are written inside the request transaction again (no pause around the staging)
python3 $M src/Portico.Api/Features/Public/Attachments/AttachmentService.cs 'await db.PauseAsync(ct);' '/* MUTANT: the connection is kept while the files are written */' $O/dotnet-g22-staging-holds-the-connection.txt "gap 22: the connection is kept while the files are written" dotnet "$SU" --also src/Portico.Api/Features/Public/Attachments/AttachmentService.cs 'try { await db.ResumeAsync(ct); }' 'try { }'
# the resumed transaction forgets the tenant (RLS would show the request nothing)
python3 $M $RDB '            foreach (var (name, value) in _settings)
                await ExecuteAsync("select set_config(@name, @value, true)", new { name, value }, ct);
            foreach (var (name, value) in _promoted)
                await ExecuteAsync' '            foreach (var (name, value) in _promoted)
                await ExecuteAsync' $O/dotnet-g22-resume-forgets-the-tenant.txt "gap 22: the connection taken again after the files are written carries no tenant" dotnet "$SU|$F~Round4QuotaTests|$F~FileLifecycle"
# a failed write leaves what it had already staged on disk
python3 $M src/Portico.Api/Features/Public/Attachments/AttachmentService.cs '            foreach (var one in staged) await store.DiscardAsync(one);
            System.Runtime' '            /* MUTANT: the staged files are not discarded */
            System.Runtime' $O/dotnet-g22-failed-write-keeps-the-staged-files.txt "gap 22: a request whose files cannot all be written leaves the ones it had written in the staging area" dotnet "$SU"
# the guards
python3 $M src/Portico.Api/Features/Scanning/ScannerHost.cs 'throw new InvalidOperationException("Scanner:Clamd:Endpoint must be configured outside Development and Testing (tcp://host:port or unix:///path).");' '{ }' $O/dotnet-guard-clamd-endpoint-not-required.txt "a missing Scanner:Clamd:Endpoint no longer stops a Production scanner process" dotnet "$F~ScannerRoleTests"
python3 $M $IN 'throw new InvalidOperationException("Intake:BodyDeadlineSeconds must be configured outside Development and Testing (whole seconds, at least 1): there is no default, because the deadline is a decision about how long one upload may hold the server.");' '{ }' $O/dotnet-guard-body-deadline-not-required.txt "a missing Intake:BodyDeadlineSeconds no longer stops a Production host" dotnet "$F~AttachmentRound1Tests"
python3 $M $IN 'seconds < 1 || seconds > MaxBodyDeadlineSeconds)' 'seconds > MaxBodyDeadlineSeconds)' $O/dotnet-guard-body-deadline-zero-accepted.txt "a body deadline of 0 or less is accepted" dotnet "$F~AttachmentRound1Tests"
python3 $M $IN 'seconds < 1 || seconds > MaxBodyDeadlineSeconds)' 'seconds < 1)' $O/dotnet-guard-body-deadline-uncapped.txt "a body deadline above an hour is accepted" dotnet "$F~AttachmentRound1Tests"
python3 $M $RDB 'if (_promoted.Count > 0) throw new InvalidOperationException("A request that has promoted its identity (a verified staff member or business) cannot pause its transaction.");' '/* MUTANT */' $O/dotnet-g22-pause-after-promotion-allowed.txt "gap 22 hardening: a request that has promoted its identity may pause" dotnet "$F~PauseResumeHardeningTests"
python3 $M $RDB 'if (IsSignInConnection) throw new InvalidOperationException("The sign-in connection cannot be paused: its transaction is the sign-in itself.");' '/* MUTANT */' $O/dotnet-g22-pause-on-the-sign-in-connection-allowed.txt "gap 22 hardening: the sign-in connection may pause" dotnet "$F~PauseResumeHardeningTests"
python3 $M $RDB '            _transaction = null;
            _connection = null;
            _completed = true;
            throw;' '            throw;   // MUTANT: a failed resume keeps what it had' $O/dotnet-g22-failed-resume-keeps-its-connection.txt "gap 22 hardening: a resume that cannot replay its settings keeps its connection and transaction" dotnet "$F~PauseResumeHardeningTests"


# ---- gap 21c: the scanner credential is not in the web process; the scanner is a process of its own ----
PRG=src/Portico.Api/Program.cs
SCH=src/Portico.Api/Features/Scanning/ScannerHost.cs
WAK=src/Portico.Api/Features/Scanning/ScanWake.cs
LIS=src/Portico.Api/Features/Scanning/ScanWakeListener.cs
GRD=src/Portico.Api/Infrastructure/Db/ScannerRoleGuard.cs
SR="$F~ScannerRoleTests"
python3 $M $PRG 'services.AddHostedService<DbRoleGuard>();' 'services.AddHostedService<DbRoleGuard>(); services.AddPorticoScannerDataSource();   // MUTANT: the web process registers the scanner data source again' $O/dotnet-g21c-scanner-registered-in-the-web-role.txt "gap 21c: the web process registers the scanner data source (and so its credential)" dotnet "$SR|$F~ArchitectureTests"
python3 $M $PRG 'PorticoRoles.AssertWebHoldsNoScannerCredential(builder.Configuration);' '/* MUTANT: the web process may hold the scanner credential */' $O/dotnet-g21c-web-accepts-the-scanner-credential.txt "gap 21c: the web process starts with ConnectionStrings:Scanner set" dotnet "$SR"
python3 $M $SCH 'foreach (var other in new[] { "App", "Auth" })' 'foreach (var other in Array.Empty<string>())' $O/dotnet-g21c-scanner-accepts-the-app-login.txt "gap 21c: the scanner process starts with the App or Auth login beside its own" dotnet "$SR"
python3 $M $WAK '_ = Task.Run(SendAsync);' '{ }   // MUTANT: nothing is sent' $O/dotnet-g21c-no-notify.txt "gap 21c: the web process never notifies the scanner" dotnet "$SR|$F~DocumentScanTests|$F~The_real_worker_loop"
python3 $M $LIS 'await using (var listen = new NpgsqlCommand($"listen {ScanWake.Channel}", conn)) await listen.ExecuteNonQueryAsync(stoppingToken);' '/* MUTANT: never listens */' $O/dotnet-g21c-scanner-never-listens.txt "gap 21c: the scanner process never LISTENs (only its interval would find a file)" dotnet "$SR|$F~The_real_worker_loop"
python3 $M $GRD 'if (user != "portico_scanner" || login != "portico_scanner")' 'if (false)' $O/dotnet-g21c-scanner-guard-identity-removed.txt "gap 21c: the scanner process does not check that its login is portico_scanner" dotnet "$SR"
python3 $M $GRD '        "list_tenant_ids()",
        "list_tenants_with_pending()",' '        "list_tenants_with_pending()",' $O/dotnet-g21c-scanner-guard-pin-drift.txt "gap 21c: the scanner guard's expected EXECUTE set no longer matches the pin" dotnet "$SR"
python3 $M src/Portico.Api/Features/Scanning/DocumentScanService.cs 'public void RequestScan() => wake.Wake();' 'public void RequestScan() { }' $O/dotnet-g21c-request-path-does-not-ask.txt "gap 21c: a pending download no longer asks the scanner to look" dotnet "$SR|$F~DocumentScanTests|$F~The_real_worker_loop"
python3 $M $SCH '_ = services.GetRequiredService<ClamdEndpointProvider>();' '/* MUTANT */' $O/dotnet-g21c-explicit-clamd-check-removed.txt "gap 21c: the scanner's explicit clamd endpoint check at start is removed (the unit test of the check alone; since W2.8 the canary resolves the same endpoint outside Development and Testing, so the test that kills it runs where the canary is off)" dotnet "$F~ScannerWakePathTests|$F~ScannerCanaryTests"

# ---- gap 21c round 1: the wake paths, the guard's breadth, argv, keepalive ----
WRK=src/Portico.Api/Features/Scanning/ScanWorker.cs
WP="$F~ScannerWakePathTests"
python3 $M $WRK 'wait = pass.MoreWaiting ? TimeSpan.Zero : ScanInterval;' 'wait = pass.MoreWaiting ? TimeSpan.Zero : TimeSpan.FromDays(1);   // MUTANT: the scanner never polls' $O/dotnet-r1-scanner-never-polls.txt "21c round 1: the scanner never polls (only a wake could get a file scanned)" dotnet "$WP"
python3 $M $LIS 'try { await Task.Delay(pause, stoppingToken); } catch (OperationCanceledException) { return; }' 'return;   // MUTANT: no reconnect' $O/dotnet-r1-listener-never-reconnects.txt "21c round 1: the listener does not reconnect after its connection is terminated" dotnet "$WP"
python3 $M $WAK 'public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(1);' 'public static readonly TimeSpan MinGap = TimeSpan.Zero;' $O/dotnet-r1-mingap-zero.txt "21c round 1: no gap between NOTIFYs (every wake is one)" dotnet "$WP"
python3 $M $WAK 'else { _trailingScheduled = true; wait = MinGap - since; }' 'else return;   // MUTANT: a wake inside the gap is dropped' $O/dotnet-r1-trailing-notify-dropped.txt "21c round 1: a wake inside the gap is dropped (the old behaviour)" dotnet "$WP"
python3 $M $GRD 'if (attributes.CreateRole) throw' 'if (false) throw' $O/dotnet-r1-guard-createrole.txt "21c round 1: the guard no longer refuses CREATEROLE" dotnet "$WP"
python3 $M $GRD 'if (attributes.CreateDb) throw' 'if (false) throw' $O/dotnet-r1-guard-createdb.txt "21c round 1: the guard no longer refuses CREATEDB" dotnet "$WP"
python3 $M $GRD 'if (attributes.Replication) throw' 'if (false) throw' $O/dotnet-r1-guard-replication.txt "21c round 1: the guard no longer refuses REPLICATION" dotnet "$WP"
python3 $M $GRD 'if (schemas.Count > 0) throw' 'if (false) throw' $O/dotnet-r1-guard-schema-create.txt "21c round 1: the guard no longer refuses CREATE on a schema" dotnet "$WP"
python3 $M $GRD 'if (await conn.ExecuteScalarAsync<bool>("select has_database_privilege(@role, current_database(), '"'"'CREATE'"'"')", new { role }))' 'if (false)' $O/dotnet-r1-guard-database-create.txt "21c round 1: the guard no longer refuses CREATE on the database" dotnet "$WP"
python3 $M $SCH 'var ok = args.Length == 0 ||' 'var ok = true || args.Length == 0 ||' $O/dotnet-r1-argv-unchecked.txt "21c round 1: the scanner process accepts any command-line argument" dotnet "$WP"
python3 $M src/Portico.Api/Infrastructure/Db/ScannerDb.cs 'builder.KeepAlive = DefaultKeepaliveSeconds;' '{ }   // MUTANT: no keepalive' $O/dotnet-r1-no-keepalive.txt "21c round 1: the scanner's connection has no keepalive" dotnet "$WP"
python3 $M src/Portico.Api/Features/Scanning/DocumentScanService.cs 'public void RequestScan() => wake.Wake();' 'public void RequestScan() { db.PauseAsync(); wake.Wake(); }' $O/dotnet-r1-pause-called-from-another-file.txt "21c round 1: a request service calls PauseAsync (the caller pin)" dotnet "$F~ArchitectureTests"
python3 $M $IN 'seconds > MaxBodyDeadlineSeconds)' 'seconds >= MaxBodyDeadlineSeconds)' $O/dotnet-r1-deadline-bound-off-by-one.txt "21c round 1: a body deadline of exactly an hour is refused (>= instead of >)" dotnet "$F~AttachmentRound1Tests"

# ---- gap 21f: encrypted PDFs ----
python3 $M src/Portico.Api/Features/Public/Attachments/AttachmentChecker.cs 'if (state == FileSniffer.PdfEncryption.Encrypted)' 'if (false)' $O/dotnet-g21f-encrypted-pdf-accepted.txt "gap 21f: an encrypted PDF is accepted" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF 'if (matched >= EncryptName.Length || decoded != EncryptName[matched]) return false;' 'if (matched >= EncryptName.Length) return true; if (decoded != EncryptName[matched]) return false;' $O/dotnet-g21f-longer-key-taken-for-encrypt.txt "gap 21f: /EncryptMetadata is taken for /Encrypt (the name is not read whole)" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF 'carried = Math.Min(span.Length, CarriedBytes);' 'carried = 0;' $O/dotnet-g21f-key-split-across-blocks.txt "gap 21f: a name split across two 64 KB reads is missed" dotnet "$F~EncryptedPdfTests"
# ---- W2.8: fail closed on a read error, the startup canary ----
SCH2=src/Portico.Api/Features/Scanning/ScannerHost.cs
python3 $M $SNF '{ failureKind = e.GetType().Name; return PdfEncryption.Unreadable; }
        finally' '{ failureKind = e.GetType().Name; return PdfEncryption.None; }
        finally' $O/dotnet-w28-read-error-passes-as-unencrypted.txt "W2.8: a read error while looking for /Encrypt means unencrypted (the old behaviour)" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF 'try { origin = s.Position; }
        catch (Exception e) when (IsReadFailure(e)) { failureKind = e.GetType().Name; return PdfEncryption.Unreadable; }' 'try { origin = s.Position; }
        catch (Exception e) when (IsReadFailure(e)) { failureKind = e.GetType().Name; return PdfEncryption.None; }' $O/dotnet-w28-position-error-passes-as-unencrypted.txt "W2.8: a stream whose position cannot be read counts as unencrypted" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF 'try { s.Position = origin; }
            catch (Exception e) when (IsReadFailure(e)) { }' 's.Position = origin;' $O/dotnet-w28-position-restore-failure-escapes.txt "W2.8: a failure to put the position back replaces the verdict with an exception" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF 'or UnauthorizedAccessException or InvalidOperationException or ArgumentException;' 'or InvalidOperationException or ArgumentException;' $O/dotnet-w28-unauthorized-read-not-failed-closed.txt "W2.8: an UnauthorizedAccessException while reading is not failed closed" dotnet "$F~EncryptedPdfTests"
python3 $M $SCH2 'if (!outcome.Passed)
            throw' 'if (false)
            throw' $O/dotnet-w28-no-startup-canary.txt "W2.8: the scanner starts whatever the canaries answer" dotnet "$F~ScannerCanaryTests"
python3 $M src/Portico.Api/Features/Scanning/ScanCanaryGate.cs '(!env.IsDevelopment() && !env.IsEnvironment("Testing")) ||' 'false ||' $O/dotnet-w28-canary-opt-in-in-production.txt "W2.8: the canary is opt-in outside Development and Testing too (a setting can turn it off)" dotnet "$F~ScannerCanaryTests|$F~ScanCanaryGateTests"
python3 $M src/Portico.Api/Features/Scanning/ScanCanaryGate.cs 'GetValue("Scanner:Clamd:EncryptedCanary", false)' 'GetValue("Scanner:Clamd:EncryptedCanary", true)' $O/dotnet-w28-canary-on-by-default-in-testing.txt "W2.8: the canary runs in Testing without being asked (every rig needs a real clamd)" dotnet "$F~ScannerCanaryTests|$F~ScanCanaryGateTests"
python3 $M src/Portico.Api/Features/Scanning/ScanCanary.cs 'r.Verdict == ScanVerdict.Infected && string.Equals(r.Detail, PdfAnswer, StringComparison.Ordinal);' 'r.Verdict == ScanVerdict.Infected;' $O/dotnet-w28-canary-passes-any-found.txt "W2.8: the PDF canary passes on any FOUND, not the encrypted-PDF heuristic" dotnet "$F~ScannerCanaryTests"
python3 $M src/Portico.Api/Features/Scanning/ScanCanary.cs 'r.Verdict == ScanVerdict.Infected && string.Equals(r.Detail, PdfAnswer, StringComparison.Ordinal);' 'r.Verdict != ScanVerdict.Failed;' $O/dotnet-w28-canary-passes-an-ok.txt "W2.8: the PDF canary passes when clamd says OK" dotnet "$F~ScannerCanaryTests"
python3 $M src/Portico.Api/Features/Scanning/ScanCanary.cs '/Encrypt 4 0 R' '/Encrypts 4 0 R' $O/dotnet-w28-canary-has-no-encrypt-entry.txt "W2.8: the canary PDF carries no /Encrypt entry" dotnet "$F~ScannerCanaryTests"
# ---- W2.9: the canary gate, the archive canary, the start order, unreadable vs password-protected, encrypted zip entries ----
GATE=src/Portico.Api/Features/Scanning/ScanCanaryGate.cs
CAN=src/Portico.Api/Features/Scanning/ScanCanary.cs
ATC=src/Portico.Api/Features/Public/Attachments/AttachmentChecker.cs
ZCD=src/Portico.Api/Features/Public/Attachments/ZipCentralDirectory.cs
ZCZ=src/Portico.Api/Features/Scanning/ZipCryptoZip.cs
GT="$F~ScanCanaryGateTests"
python3 $M $GATE '            return _passing;
        }
        finally' '            return true;
        }
        finally' $O/dotnet-w29-gate-allows-after-a-failed-canary.txt "W2.9: scanning goes on after the canaries FAILED (the gate answers true)" dotnet "$GT"
python3 $M $GATE 'if (!atPassStart && !_dirty && !stale) return _passing;' 'if (!_dirty && !stale) return _passing;' $O/dotnet-w29-no-recheck-at-pass-start.txt "W2.9: the canaries are not asked again at the start of a pass (a restart between passes goes unseen)" dotnet "$GT"
python3 $M $GATE 'var stale = !_everChecked || _time.GetElapsedTime(_checkedAt) >= Interval;' 'var stale = !_everChecked;' $O/dotnet-w29-no-recheck-when-the-answer-is-old.txt "W2.9: an old canary answer is trusted for ever (no interval)" dotnet "$GT"
python3 $M $GATE 'if (!atPassStart && !_dirty && !stale) return _passing;' 'if (!atPassStart && !stale) return _passing;' $O/dotnet-w29-no-recheck-after-a-clamd-failure.txt "W2.9: a clamd connection failure does not make the next document wait for a fresh canary" dotnet "$GT"
python3 $M src/Portico.Api/Features/Scanning/ScanRunner.cs 'if (allowed && (kind == FailureKind.Infrastructure || kind == FailureKind.Timeout)) _gate?.ClamdFailed();' '{ }' $O/dotnet-w29-runner-does-not-mark-a-clamd-failure.txt "W2.9: the runner never tells the gate that clamd failed" dotnet "$GT"
python3 $M src/Portico.Api/Features/Scanning/ScanRunner.cs 'var allowed = _gate is null || await _gate.AllowsScanningAsync(atPassStart: false, ct);' 'var allowed = true;' $O/dotnet-w29-runner-ignores-the-gate.txt "W2.9: the runner scans whatever the gate says" dotnet "$GT"
python3 $M src/Portico.Api/Features/Scanning/ScanRunner.cs 'AllowsScanningAsync(atPassStart: false, ct);       // asked again here only' 'AllowsScanningAsync(atPassStart: true, ct);       // asked again here only' $O/dotnet-w29-every-document-is-a-pass-start.txt "W2.9: every document asks the canaries again (two connections per file, not per pass)" dotnet "$GT"
python3 $M $GATE 'if (!ScanCanary.AnswersEncryptedZip(result))' 'if (false)' $O/dotnet-w29-archive-canary-not-checked.txt "W2.9: the archive canary's answer is not checked (ScanArchive no goes unseen)" dotnet "$F~ScannerCanaryTests|$GT"
python3 $M $CAN 'r.Verdict == ScanVerdict.Infected && string.Equals(r.Detail, ZipAnswer, StringComparison.Ordinal);' 'r.Verdict == ScanVerdict.Infected;' $O/dotnet-w29-archive-canary-passes-any-found.txt "W2.9: the archive canary passes on any FOUND" dotnet "$F~ScannerCanaryTests"
python3 $M $CAN 'string.Equals(r.Detail, PdfAnswer, StringComparison.Ordinal);' 'r.Detail.Contains("Encrypted", StringComparison.Ordinal);' $O/dotnet-w29-pdf-canary-name-contains-encrypted.txt "W2.9: any FOUND whose name merely contains 'Encrypted' passes the PDF canary" dotnet "$F~ScannerCanaryTests"
python3 $M $ZCZ 'BinaryPrimitives.WriteUInt16LittleEndian(header[8..], (ushort)(part.Encrypted ? 1 : 0));' 'BinaryPrimitives.WriteUInt16LittleEndian(header[8..], 0);' $O/dotnet-w29-canary-zip-not-flagged-encrypted.txt "W2.9: the archive canary's central directory entry does not carry the encrypted flag" dotnet "$F~ScannerCanaryTests|$F~EncryptedZipTests"
python3 $M $SCH2 '        services.AddHostedService<ScannerStartupCheck>();
        services.AddHostedService<ScannerRoleGuard>();' '        services.AddHostedService<ScannerRoleGuard>();
        services.AddHostedService<ScannerStartupCheck>();' $O/dotnet-w29-guard-before-the-check.txt "W2.9: the role guard starts before the canary check" dotnet "$F~ScannerCanaryTests"
python3 $M $SCH2 '        services.AddHostedService<ScannerRoleGuard>();
        services.AddPorticoScanner();' '        services.AddPorticoScanner();
        services.AddHostedService<ScannerRoleGuard>();' $O/dotnet-w29-worker-before-the-guard.txt "W2.9: the worker starts before the role guard" dotnet "$F~ScannerCanaryTests"
python3 $M $SNF 'if (anyEncrypted) return false;' '' $O/dotnet-w29-encrypted-zip-entry-accepted.txt "W2.9: a Word document with an encrypted entry is accepted by the sniffer" dotnet "$F~EncryptedZipTests"
python3 $M $ZCD 'directory.AsSpan(p + 8)) & 1) != 0;' 'directory.AsSpan(p + 8)) & 2) != 0;' $O/dotnet-w29-zip-flag-bit-misread.txt "W2.9: the central directory walk reads the wrong general-purpose flag bit" dotnet "$F~EncryptedZipTests|$F~ScannerCanaryTests"
python3 $M $ATC 'if (type is null && HasEncryptedEntry(file))' 'if (false)' $O/dotnet-w29-encrypted-docx-told-wrong-message.txt "W2.9: a password-protected Word document is told 'not a type we accept'" dotnet "$F~EncryptedZipTests"
python3 $M $ATC 'if (state == FileSniffer.PdfEncryption.Unreadable)' 'if (false)' $O/dotnet-w29-unreadable-pdf-accepted.txt "W2.9: a PDF that could not be read is accepted" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF '{ failureKind = e.GetType().Name; return PdfEncryption.Unreadable; }
        finally' '{ failureKind = e.GetType().Name; return PdfEncryption.Encrypted; }
        finally' $O/dotnet-w29-unreadable-reported-as-password.txt "W2.9: a read failure is reported as a password" dotnet "$F~EncryptedPdfTests"
python3 $M $ATC 'log?.LogWarning("An uploaded PDF could not be read to check it for a password, so it was refused (field {Field}, failure {Failure})", field.Key, failureKind);' '{ }' $O/dotnet-w29-unreadable-not-logged.txt "W2.9: a refused unreadable file is not logged" dotnet "$F~EncryptedPdfTests"
python3 $M $ATC '(field {Field}, failure {Failure})", field.Key, failureKind);' '(field {Field}, failure {Failure})", name, failureKind);' $O/dotnet-w29-log-names-the-file.txt "W2.9: the warning carries the uploaded file's name" dotnet "$F~EncryptedPdfTests"
# ---- W2.10 (gap 27): the size words, the drain, the 413 page, the form's cap, the one live region ----
PRE="$F~UploadPrecheckServerTests|$F~BodyDrainTests|$F~Round2AccessibilityTests|$F~Round3AccessibilityTests|$F~PublicAttachmentTests"
python3 $M $AS_CHK 'AttachmentRules.FormatSizeAgainst(file.Length, rules.MaxBytes)' 'AttachmentRules.FormatSize(file.Length)' $O/dotnet-w210-sentence-rounds-to-nearest.txt "W2.10: the per-file sentence rounds a size over its limit to the nearest (10.04 MB reads 10 MB)" dotnet "$PRE"
python3 $M $AS_CHK 'var kb = Math.Max(1, roundUp ? (bytes + 1023) / 1024 : (bytes + 512) / 1024);' 'var kb = Math.Max(1, (bytes + 512) / 1024);' $O/dotnet-w210-kilobytes-never-round-up.txt "W2.10: KB sizes over their limit round to the nearest" dotnet "$PRE"
python3 $M $AS_CHK 'var tenths = roundUp ? (bytes * 10 + Mb - 1) / Mb : (bytes * 10 + Mb / 2) / Mb;' 'var tenths = (bytes * 10 + Mb / 2) / Mb;' $O/dotnet-w210-megabytes-never-round-up.txt "W2.10: MB sizes over their limit round to the nearest" dotnet "$PRE"
python3 $M $AS_CHK 'Each file can be up to {AttachmentRules.FormatSize(rules.MaxBytes)}. Choose a smaller file.' 'Choose a smaller file.' $O/dotnet-w210-sentence-without-the-limit.txt "W2.10: the server's per-file sentence does not name the limit" dotnet "$PRE"
python3 $M src/Portico.Api/Web/RequestTooLargeGuard.cs 'public static long DrainBoundFor(long limit) => 2 * limit;' 'public static long DrainBoundFor(long limit) => limit;' $O/dotnet-w210-drain-bound-is-the-limit.txt "W2.10: the drain bound is the limit, not twice it" dotnet "$PRE"
python3 $M src/Portico.Api/Web/BodyDrain.cs 'if (declared is { } d && d > bound) return DrainOutcome.OverTheBound;' '{ }' $O/dotnet-w210-drain-reads-a-body-over-the-bound.txt "W2.10: a body that declares more than the bound is read anyway" dotnet "$PRE"
python3 $M src/Portico.Api/Web/BodyDrain.cs 'timeout.CancelAfter(budget);' '{ }' $O/dotnet-w210-drain-has-no-time-budget.txt "W2.10: the drain has no time budget" dotnet "$PRE"
python3 $M src/Portico.Api/Web/BodyDrain.cs 'if (context.Request.Headers.Expect.ToString().Contains("100-continue", StringComparison.OrdinalIgnoreCase)) return;' '{ }' $O/dotnet-w210-drain-ignores-expect-continue.txt "W2.10: the drain waits for a body that was never sent (Expect: 100-continue)" dotnet "$PRE|$F~RequestTooLargeGuardTests"
python3 $M src/Portico.Api/Web/RequestTooLargeGuard.cs '<p>To keep your answers, use your browser'"'"'s Back button. Most browsers keep what you typed, but you will need to choose your files again.</p>' '' $O/dotnet-w210-413-page-without-the-back-instruction.txt "W2.10: the 413 page drops the Back-button instruction" dotnet "$PRE"
python3 $M src/Portico.Api/Web/RequestTooLargeGuard.cs 'The size limit for each file is shown under its file box on the form. Remove or shrink the largest files, then send the form again.' 'Each file can be up to 10 MB and you can attach up to 5 files. Remove or shrink the largest files, then send the form again.' $O/dotnet-w210-413-page-states-false-numbers.txt "W2.10: the 413 page states per-file numbers that can be false for a form" dotnet "$PRE"
python3 $M src/Portico.Api/Pages/Register/Form.cshtml 'data-max-total="@(hasFiles ? FormModel.PostLimitBytes : null)"' '' $O/dotnet-w210-form-without-its-cap.txt "W2.10: the form does not carry the post cap" dotnet "$PRE|$F~PublicShellGoldenTests"
python3 $M src/Portico.Api/Pages/Register/Form.cshtml 'data-total-headroom="@(hasFiles ? Portico.Api.Web.RequestTooLargeGuardAttribute.NonMultipartLimit : null)"' '' $O/dotnet-w210-form-without-its-headroom.txt "W2.10: the form does not carry the headroom" dotnet "$PRE|$F~PublicShellGoldenTests"
python3 $M src/Portico.Api/Pages/Shared/_Field.cshtml '<p class="file-status" id="@(id)-status" role="status"></p>' '<p class="file-status" id="@(id)-status"></p>' $O/dotnet-w210-status-line-not-a-live-region.txt "W2.10: the status line is not a live region" dotnet "$PRE|$F~PublicShellGoldenTests"
python3 $M src/Portico.Api/Pages/Shared/_Field.cshtml '<div class="file-state" data-files-for="@id">' '<div class="file-state" data-files-for="@id" aria-live="polite">' $O/dotnet-w210-wrapper-is-live-again.txt "W2.10: the wrapper around the list is a live region again (the list is re-read on every change)" dotnet "$PRE|$F~PublicShellGoldenTests"
# ---- W2.9 addition A: an infrastructure failure spends nothing; B: the root must be writable ----
LDG=src/Portico.Api/Features/Scanning/ScanFailureLedger.cs
OUT="$F~ScanLedgerInfrastructureTests|$F~ScanOutageTests"
python3 $M $LDG '                ? old with { InfrastructureUntil = Clock() + Pause }' '                ? new Entry(Clock(), Add(old.Counts, kind), old.InfrastructureUntil)' $O/dotnet-w29a-infrastructure-failure-spends-attempts.txt "W2.9A: an infrastructure failure spends an attempt and doubles the wait (the old behaviour)" dotnet "$OUT"
python3 $M $LDG 'if (now < e.InfrastructureUntil) return false;' '/* MUTANT: no infrastructure pause */' $O/dotnet-w29a-no-infrastructure-pause.txt "W2.9A: an infrastructure failure sets no pause (one audit row per pass, not a minute)" dotnet "$OUT"
python3 $M $LDG '_failures.TryUpdate(id, entry with { InfrastructureUntil = default }, entry);' '{ }' $O/dotnet-w29a-recovery-does-not-lift-the-pause.txt "W2.9A: the infrastructure pause is not lifted when clamd recovers" dotnet "$OUT"
python3 $M $LDG 'new Entry(Clock(), Add(old.Counts, kind), old.InfrastructureUntil)' 'new Entry(Clock(), Add(old.Counts, kind), default)' $O/dotnet-w29a-file-failure-drops-the-infrastructure-pause.txt "W2.9A: a failure of the file's own forgets the infrastructure pause" dotnet "$OUT" --equivalent "the file's own failure sets a wait of at least a minute from NOW, which always ends later than the infrastructure pause (a minute from an earlier moment), so the dropped value can never be the one that decides MayAttempt; ClearInfrastructurePauses skips an entry whose pause is already default and lifts nothing else"
python3 $M src/Portico.Api/Features/Scanning/ScanRunner.cs 'ledger.Record(doc.Id, kind == FailureKind.Timeout ? FailureKind.Infrastructure : kind);' 'ledger.Record(doc.Id, kind);' $O/dotnet-w29a-timeout-spends-at-once.txt "W2.9A: a timeout spends the document's attempts even when nothing else in the pass was scanned" dotnet "$OUT|$F~Round5Tests"
python3 $M src/Portico.Api/Features/Scanning/ScanRunner.cs 'FailureKind.Missing : FailureKind.Infrastructure;' 'FailureKind.Missing : FailureKind.Deterministic;' $O/dotnet-w29a-outage-counted-as-the-files-fault.txt "W2.9A: an unreachable clamd counts as a deterministic failure of the document" dotnet "$OUT"
python3 $M src/Portico.Api/Features/Scanning/ScanRunner.cs 'if (passing && _gate.ConsumeRecovered()) ledger.ClearInfrastructurePauses();' '{ }' $O/dotnet-w29a-runner-never-lifts-the-pause.txt "W2.9A: the runner never lifts the infrastructure pauses when the canaries pass again" dotnet "$OUT"
python3 $M src/Portico.Api/Features/Scanning/ScanCanaryGate.cs 'if (_failedOnce) _recovered = true;' '{ }' $O/dotnet-w29a-gate-never-reports-recovery.txt "W2.9A: the gate never says it recovered" dotnet "$OUT"
python3 $M src/Portico.Api/Features/Public/Attachments/LocalDiskAttachmentStore.cs 'catch (Exception e) when (e is IOException or UnauthorizedAccessException)' 'catch (Exception e) when (e is OutOfMemoryException)' $O/dotnet-w29b-bare-os-error-on-a-readonly-root.txt "W2.9B: an unwritable root gives the operating system's bare error" dotnet "$F~AttachmentRootWriteTests"
# ---- W2.7: escaped names, the clamd wall, the membership guard, the wake clock ----
python3 $M $SNF 'decoded = (byte)(high * 16 + low);' 'decoded = b;' $O/dotnet-w27-hash-escape-not-decoded.txt "W2.7: a #xx escape in a name is not decoded (/Encr#79pt is missed)" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF 'used = 3;' 'used = 1;' $O/dotnet-w27-hash-escape-one-byte-wide.txt "W2.7: a #xx escape is stepped over as one byte, not three" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF '>= (byte)'"'"'a'"'"' and <= (byte)'"'"'f'"'"' => b - '"'"'a'"'"' + 10,' '_ when false => 0,' $O/dotnet-w27-lowercase-hex-not-read.txt "W2.7: lower-case hex digits in an escape are not read" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF '>= (byte)'"'"'A'"'"' and <= (byte)'"'"'F'"'"' => b - '"'"'A'"'"' + 10,' '_ when false => 0,' $O/dotnet-w27-uppercase-hex-not-read.txt "W2.7: upper-case hex digits in an escape are not read" dotnet "$F~EncryptedPdfTests"
python3 $M $SNF 'new ReadOnlySpan<byte>(buffer, 0, carried), atEnd: true)' 'new ReadOnlySpan<byte>(buffer, 0, 0), atEnd: true)' $O/dotnet-w27-name-at-end-of-file-missed.txt "W2.7: /Encrypt as the very last bytes of the file (no byte after it) is missed" dotnet "$F~EncryptedPdfTests"
python3 $M $WAK '{ _everSent = true; _lastSentAt = Stopwatch.GetTimestamp(); }' '{ _everSent = true; _lastSentAt = DateTime.UtcNow.Ticks; }' $O/dotnet-w27-wake-gap-on-the-wall-clock.txt "W2.7: the NOTIFY gap is read from the wall clock again" dotnet "$F~The_scan_wake_gap|$F~ScannerWakePathTests"
DBG=src/Portico.Api/Infrastructure/Db/DbRoleGuard.cs
python3 $M $DBG 'or ((r.rolcreaterole or r.rolcreatedb or r.rolreplication) and' 'or ((false or r.rolcreatedb or r.rolreplication) and' $O/dotnet-w27-guard-ignores-createrole-membership.txt "W2.7: the membership check no longer flags a CREATEROLE role" dotnet "$F~RoleMembershipGuardTests"
python3 $M $DBG 'or ((r.rolcreaterole or r.rolcreatedb or r.rolreplication) and' 'or ((r.rolcreaterole or false or r.rolreplication) and' $O/dotnet-w27-guard-ignores-createdb-membership.txt "W2.7: the membership check no longer flags a CREATEDB role" dotnet "$F~RoleMembershipGuardTests"
python3 $M $DBG 'or ((r.rolcreaterole or r.rolcreatedb or r.rolreplication) and' 'or ((r.rolcreaterole or r.rolcreatedb or false) and' $O/dotnet-w27-guard-ignores-replication-membership.txt "W2.7: the membership check no longer flags a REPLICATION role" dotnet "$F~RoleMembershipGuardTests"
python3 $M $DBG " or r.rolname ~ '^pg_')\";" ')";' $O/dotnet-w27-guard-ignores-pg-server-roles.txt "W2.7: the membership check no longer flags the pg_* server roles" dotnet "$F~RoleMembershipGuardTests"
python3 $M $DBG "and r.rolname <> 'portico_scanner') or" ") or" $O/dotnet-w27-guard-scanner-own-attributes-misworded.txt "W2.7: the scanner's own attributes are flagged by the membership check too, ahead of the refusal that names them" dotnet "$F~ScannerWakePathTests"
# ---- W2.5: the received page ----
python3 $M src/Portico.Api/Pages/Register/Form.cshtml '<p class="next-steps">' '<p class="next-stepz">' $O/dotnet-w25-next-steps-line-removed.txt "W2.5: the received page no longer says what happens next" dotnet "$F~FormsSayOnlyTrueTests"
python3 $M src/Portico.Api/Pages/Register/Form.cshtml '@if (Tenant.SupportEmail is not null || Tenant.SupportPhone is not null)
        {
            <p class="contact">' '@if (true)
        {
            <p class="contact">' $O/dotnet-w25-contact-invented-for-a-tenant-with-none.txt "W2.5: a contact line is shown even for a tenant with no contact details" dotnet "$F~FormsSayOnlyTrueTests"
# ---- W2.9.1: a batch's clean verdicts wait for a canary after the batch; the local header's flag; a zip inside a Word document; the start order ----
GATE_T="$F~ScanCanaryGateTests"
ZIPT="$F~EncryptedZipTests"
python3 $M $RUN 'if (held is not null) { held.Add((doc, result.Detail)); return Outcome.Held; }' '/* MUTANT: a clean answer is recorded at once */' $O/dotnet-w291-clean-recorded-at-once.txt "W2.9.1: a clean answer is recorded as soon as it comes, not after the canary that follows the batch" dotnet "$GATE_T"
python3 $M $RUN 'var trusted = await _gate!.AllowsScanningAsync(atPassStart: true, ct);' 'var trusted = true;   // MUTANT: the canary after the batch is not asked' $O/dotnet-w291-no-canary-after-the-batch.txt "W2.9.1: no canary is asked after the batch, so a held clean answer is always released" dotnet "$GATE_T"
python3 $M $RUN 'var trusted = await _gate!.AllowsScanningAsync(atPassStart: true, ct);' 'await _gate!.AllowsScanningAsync(atPassStart: true, ct); var trusted = true;   // MUTANT: asked, answer ignored' $O/dotnet-w291-canary-after-the-batch-ignored.txt "W2.9.1: the canary after the batch is asked and its answer is ignored" dotnet "$GATE_T"
python3 $M $RUN 'var trusted = await _gate!.AllowsScanningAsync(atPassStart: true, ct);' 'var trusted = await _gate!.AllowsScanningAsync(atPassStart: false, ct);' $O/dotnet-w291-canary-after-the-batch-uses-the-cached-answer.txt "W2.9.1: the canary after the batch is only asked when the cached answer is old or a failure came, so it reuses the answer from the start of the pass" dotnet "$GATE_T"
python3 $M $RUN 'if (held is { Count: > 0 })' 'if (false)' $O/dotnet-w291-held-answers-never-released.txt "W2.9.1: the held clean answers are never released, even when the canary passes" dotnet "$GATE_T"
python3 $M $RUN 'if (held is { Count: > 0 })' 'if (held is { Count: >= 0 })' $O/dotnet-w291-canary-after-a-batch-with-nothing-clean.txt "W2.9.1: a batch with nothing clean in it still asks for a canary after it" dotnet "$GATE_T"
python3 $M $RUN 'ledger.Record(doc.Id, FailureKind.Infrastructure);' 'ledger.Record(doc.Id, FailureKind.Deterministic);' $O/dotnet-w291-untrusted-answer-spends-the-documents-patience.txt "W2.9.1: a document whose clean answer was not trusted is charged as the document's own failure (its pause is not lifted when the daemon recovers)" dotnet "$GATE_T"
python3 $M src/Portico.Api/Features/Public/Attachments/ZipCentralDirectory.cs 'if (localBit != centralBit) anyEncrypted = true;' '{ }' $O/dotnet-w291-local-flag-not-compared.txt "W2.9.1: a local header that says encrypted while the central directory says not is not noticed" dotnet "$ZIPT"
python3 $M src/Portico.Api/Features/Public/Attachments/ZipCentralDirectory.cs 'if (BinaryPrimitives.ReadUInt32LittleEndian(local) != LocalSignature) return false;' '{ }' $O/dotnet-w291-local-signature-not-checked.txt "W2.9.1: the bytes where a local header should be are read without checking they are one" dotnet "$ZIPT"
python3 $M $SNF 'if (StartsWithLocalHeaderSignature(entry)) return false;' '{ }' $O/dotnet-w291-nested-zip-accepted.txt "W2.9.1: a part that is itself a zip is accepted" dotnet "$ZIPT"
python3 $M $SNF 'return head.SequenceEqual(new byte[] { 0x50, 0x4B, 0x03, 0x04 });' 'return head[..2].SequenceEqual(new byte[] { 0x50, 0x4B });' $O/dotnet-w291-nested-zip-signature-two-bytes.txt "W2.9.1: any part that starts with the letters PK is taken for a zip" dotnet "$ZIPT"
python3 $M src/Portico.Api/Features/Scanning/ScannerHost.cs 'services.Configure<HostOptions>(options => options.ServicesStartConcurrently = false);' '/* MUTANT: the start order is left to the host and its configuration */' $O/dotnet-w291-start-concurrency-not-pinned.txt "W2.9.1: the services' start is left to the host's own key, which can start them together" dotnet "$F~ScannerCanaryTests"
python3 $M src/Portico.Api/Features/Scanning/ScannerHost.cs 'options.ServicesStartConcurrently = false' 'options.ServicesStartConcurrently = true' $O/dotnet-w291-start-concurrency-pinned-on.txt "W2.9.1: the services are pinned to start together" dotnet "$F~ScannerCanaryTests"
# ---- W2.6: the production IStaffDocumentSource (the bytes seam of a staff download) ----
SRC6=src/Portico.Api/Features/Staff/AttachmentDocumentSource.cs
T6="$F~StaffDocumentSource|$F~DocumentScanTests"
python3 $M $SRC6 'if (record is null || record.ScanStatus != "clean") return DocumentRead.Missing;' 'if (record is null || record.ScanStatus != "clean") return DocumentRead.Missing; path = store.PathFor(record.TenantId, storageKey);   // MUTANT: the tenant the ROW names, not the one asked about' $O/dotnet-w26-tenant-prefix-from-the-row.txt "W2.6: the file is looked for under the tenant the database row names, not the tenant asked about, so another tenant's key is served" dotnet "$T6"
python3 $M $SRC6 'if (record is null || record.ScanStatus != "clean") return DocumentRead.Missing;' 'if (record is null) return DocumentRead.Missing;' $O/dotnet-w26-not-clean-is-opened.txt "W2.6: a file that is pending, infected or skipped is opened" dotnet "$T6"
python3 $M $SRC6 'catch (ArgumentException) { return DocumentRead.Missing; }' 'catch (ArgumentException) { throw; }' $O/dotnet-w26-bad-key-throws.txt "W2.6: a key the store refuses (../, rooted, not uuid/uuid) is an exception, not a refusal" dotnet "$T6"
python3 $M $SRC6 'if (content.Length + read > AttachmentRules.HardMaxBytes)' 'if (false)' $O/dotnet-w26-size-cap-dropped.txt "W2.6: a file over the size cap is read into memory and served" dotnet "$T6"
python3 $M src/Portico.Api/Program.cs 'services.AddScoped<IStaffDocumentSource>(sp => sp.GetRequiredService<AttachmentDocumentSource>());' '/* MUTANT: the source is not registered */' $O/dotnet-w26-source-not-registered.txt "W2.6: IStaffDocumentSource is not registered, so main's route answers 503 for every clean file" dotnet "$T6"
python3 $M src/Portico.Api/Program.cs 'services.AddScoped<IStoredDocuments, RequestStoredDocuments>();' '/* MUTANT: the lookup is not registered */' $O/dotnet-w26-lookup-not-registered.txt "W2.6: the source's database lookup is not registered, so no download can be built" dotnet "$T6"
python3 $M src/Portico.Api/Features/Scanning/DocumentEndpoints.cs 'await audit.WriteAsync("document.download_blocked", "submission_document", doc.Id, after: new { reason = "checksum_mismatch" }, ct: ct);' 'await Task.CompletedTask;   // MUTANT: the refusal is not audited' $O/dotnet-w26-changed-file-refusal-not-audited.txt "W2.6: the refusal of a file changed after its scan leaves no audit row" dotnet "$T6"
python3 $M src/Portico.Api/Features/Scanning/DocumentEndpoints.cs 'if (read.Status == DocumentReadStatus.Changed)' 'if (false)' $O/dotnet-w26-changed-file-served.txt "W2.6: the route does not act on a changed file" dotnet "$T6"
