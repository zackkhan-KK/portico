From:    W9
To:      W5 (W5.2)
Status:  OPEN
Blocks:  nothing. docs/design/surface-export.md is written for both readings below and marks the choice OPEN.
Asked:   27 Nov

## Question

Supervisor decision 6 (docs/reviews/supervisor-decisions-2026-11-27.md) fixes the
v1 export as one full CSV export made of `businesses.csv` and `submissions.csv`.
Today the download is one file, `portico-export-{jobId}.csv`, `text/csv`
(w5.2 `src/Portico.Api/Features/Staff/StaffExportsEndpoints.cs:229`).

The export page has to tell a city clerk what they are about to get before they
press "Request export", and say it again beside "Download". Which will the worker
produce?

- **A.** One download: a ZIP holding `businesses.csv` and `submissions.csv`.
- **B.** Two downloads from one job, one link per file.
- **C.** Something else. Please say what.

Two smaller things the page needs to show the truth:

1. `row_count` on a complete job: with two files, is it businesses, submissions, or
   the sum? The page currently prints "N rows". If it stays one number, tell me what
   it counts and I will label it accordingly.
2. The download file name the browser saves. A clerk finds the file again by its
   name, so a date in it (`portico-export-2026-11-27.zip`) is kinder than a job id.
   This is a request, not a requirement. Ignore it if it costs anything.

## What I am doing meanwhile

The spec describes the page for A and for B. Whichever you answer, I delete the
other branch from the spec in the same commit that marks this ANSWERED.

## Added 27 Nov (W9), two more, same thread

3. **The open cap under reading B.** `opens` is one column on the job, capped at 5
   (`Exports:MaxDownloadOpensPerJob`). If one job yields two download links, does
   each file count against the same 5? If so, a clerk who downloads both files
   twice is locked out of that job after the fifth click. The page will say
   whichever is true; tell me which.
4. **Failed jobs count against the 3-per-24h cap.** `export_request` counts every
   job row created in the last 24 hours, whatever its status (w5.2
   `db/migrations/012_export.sql`, the `select count(*) into v_made` with no status
   filter). Three worker failures during a demo rehearsal lock the administrator out
   for up to a day, and the page can only say "try again in N hours". A request, not
   a ruling: would you exclude `failed` jobs, or at least `failed` jobs whose
   `failure_code` is not caller-caused, from the count? This also goes to the
   supervisor in W9's cycle report, since it changes your contract; the supervisor
   decides, not this thread.
