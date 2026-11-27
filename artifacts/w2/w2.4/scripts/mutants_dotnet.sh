#!/bin/bash
# The .NET mutants of the round-3 and round-4 code and of the scan worker, each run at the CURRENT HEAD (the tree must be clean). Logs go to artifacts/w2/w2.4/final/mutants/.
# usage: artifacts/w2/w2.4/scripts/mutants_dotnet.sh
cd "$(dirname "$0")/../../../.." || exit 1
M=artifacts/w2/w2.4/scripts/mutate.py
O=artifacts/w2/w2.4/final/mutants
AS=src/Portico.Api/Features/Public/Attachments/AttachmentService.cs
RUN=src/Portico.Api/Features/Scanning/ScanRunner.cs

python3 $M $AS '            try { await store.DeleteAsync(session.TenantId, key); }
            catch (Exception e) { log.LogWarning(e, "Could not remove stored attachment {Key} after a failed commit", key); }' '            await Task.CompletedTask; /* MUTANT: the files of a refused commit are not removed */' $O/dotnet-delete-on-rollback-removed.txt "the removal of files after a definitely-refused commit is deleted" dotnet "FullyQualifiedName~A_commit_the_database_refuses"
python3 $M $AS 'if (!IsDefiniteRollback(cause)) { _tracked = null; return; }' '/* MUTANT: every failure deletes */' $O/dotnet-lost-commit-deletes.txt "an unknown commit outcome also deletes the files" dotnet "FullyQualifiedName~A_commit_whose_outcome_is_not_known"
python3 $M db/migrations/011_submit_v2.sql "  perform pg_advisory_xact_lock(hashtextextended('portico.upload_quota:' || p_tenant::text, 0));" "  -- MUTANT: no advisory lock" $O/dotnet-quota-lock-removed.txt "the per-tenant advisory lock before the quota counts is removed" dotnet "FullyQualifiedName~Eight_requests_racing"
python3 $M $RUN '(scope?.Document is null || d.Id == scope.Document) && ledger.MayAttempt(d.Id)' '(scope?.Document is null || d.Id == scope.Document)' $O/dotnet-scan-pause-removed.txt "a failed scan is retried and re-audited on every pass (no pause)" dotnet "FullyQualifiedName~audited_once"
python3 $M $RUN 'if (result.Verdict == ScanVerdict.Clean && !string.Equals(sha256, doc.Checksum, StringComparison.OrdinalIgnoreCase))' 'if (false)' $O/dotnet-checksum-compare-removed.txt "the SHA-256 of what clamd scanned is no longer compared with the checksum stored at upload" dotnet "FullyQualifiedName~A_file_that_is_not_the_file|FullyQualifiedName~A_document_with_no_stored_checksum"
python3 $M src/Portico.Api/Features/Scanning/ClamdClient.cs 'return new ScanResult(ScanVerdict.Failed, $"unreachable: {e.GetType().Name}: {e.Message}");' 'return new ScanResult(ScanVerdict.Clean, "MUTANT");' $O/dotnet-clamd-error-is-clean.txt "a clamd that cannot be reached is treated as CLEAN" dotnet "FullyQualifiedName~Clamd_unreachable|FullyQualifiedName~When_clamd_is_down"
python3 $M db/migrations/011_submit_v2.sql "  if not pg_has_role(session_user, 'portico_scanner', 'member') then
    raise exception 'scanner_only' using errcode = '42501';
  end if;
  if v_tenant is null then" "  if v_tenant is null then" $O/dotnet-session-user-check-removed.txt "set_document_scan_status no longer checks that the session user is the scanner" dotnet "FullyQualifiedName~A_login_that_may_execute_the_function"
python3 $M $RUN '        detail.StartsWith("checksum_mismatch", StringComparison.Ordinal) || detail.StartsWith("size_exceeded", StringComparison.Ordinal)
        || detail.StartsWith("storage_key_invalid", StringComparison.Ordinal);' '        true;' $O/dotnet-every-failure-gives-up.txt "an outage counts toward giving up like a deterministic failure" dotnet "FullyQualifiedName~A_clamd_outage_never_gives_up|FullyQualifiedName~Only_deterministic"
python3 $M src/Portico.Api/Features/Public/Attachments/ZipCentralDirectory.cs 'if (thisDisk != 0 || startDisk != 0 || onThisDisk != declared) return false;' '/* MUTANT */' $O/dotnet-zip-disk-fields-unchecked.txt "the ZIP walk no longer requires one disk" dotnet "FullyQualifiedName~Round4SecurityTests"
python3 $M src/Portico.Api/Features/Public/Attachments/ZipCentralDirectory.cs 'if (i >= LocatorSize && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i - LocatorSize)) == Zip64LocatorSignature) return false;' '/* MUTANT */' $O/dotnet-zip64-locator-unchecked.txt "the ZIP walk no longer rejects a zip64 locator before the end record" dotnet "FullyQualifiedName~Round4SecurityTests"
python3 $M src/Portico.Api/Features/Public/Attachments/AttachmentService.cs 'if (IsUploadQuota(e) || IsLockTimeout(e)) throw new UploadQuotaException();' 'if (IsUploadQuota(e)) throw new UploadQuotaException();' $O/dotnet-lock-timeout-is-a-500.txt "a lock timeout is not the visitor's try-again-later (a 500)" dotnet "FullyQualifiedName~Round4QuotaTests"
python3 $M src/Portico.Api/Web/PublicIntakePipeline.cs 'if (mayCarryBody || context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))' 'if (context.Request.ContentLength is > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))' $O/dotnet-h2-body-unwrapped.txt "a body with no declared length is not under the deadline" dotnet "FullyQualifiedName~BodyDeadlineTests"
python3 $M src/Portico.Api/Features/Public/Attachments/FileSniffer.cs 'if (reader.NamespaceURI.Length != 0 || reader.Prefix.Length != 0)' 'if (false)' $O/dotnet-docx-namespaced-attribute-read.txt "a namespaced attribute is read as the relationship's own" dotnet "FullyQualifiedName~Round4DocxTests"
