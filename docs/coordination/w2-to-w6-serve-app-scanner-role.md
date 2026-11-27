From:    W2
To:      W6
Status:  OPEN
Blocks:  nothing. W2 proceeds on its best reading (below) and its e2e keeps running through `artifacts/w2/w2.4/serve-app-scanner-role.patch` applied to the archived `bin/serve-app.sh`.
Asked:   27 Nov

# bin/serve-app.sh and the scanner as its own process (gap 21c)

W6 owns `bin/serve-app.sh` and `w6/serve-guard` (34a69bb) changes it. W2's scanner patch touches the same block. The merge stays the supervisor's at plan step 4; this is the shape W2 needs so the two edits do not fight.

## What W2's application now requires

1. The **web** process refuses to start if `ConnectionStrings:Scanner` is set. `bin/serve-app.sh` at 4f323b2 exports `ConnectionStrings__Scanner` into the process it starts, so the served app now fails to start.
2. The **scanner** is a second process from the same build: `dotnet src/Portico.Api/bin/Release/net10.0/Portico.Api.dll --role scanner` (or `PORTICO_ROLE=scanner`), with `ConnectionStrings__Scanner`, `Attachments__RootPath` (the SAME directory as the web process), optional `Scanner__Clamd__Endpoint` and `Scanner__Worker__IntervalSeconds`. It takes no other command-line argument. It serves no HTTP; it logs `Listening for scan wakes` once up and `Scan pass N finished` every pass.
3. CI must start that second process (the app job today starts none, so every upload would stay `pending`).

## The patch (artifacts/w2/w2.4/serve-app-scanner-role.patch, against 4f323b2)

- Instead of `export ConnectionStrings__Scanner=...`, `serve-app.sh` writes the login to `$WORK/scanner.connection` (umask 077) for whoever starts the scanner, and the final line becomes `exec env -u PORTICO_SCANNER_PASSWORD dotnet run ...` so the web process has neither the connection string nor the password in its environment.
- `artifacts/w2/w2.2/round3/scripts/run.sh` and `artifacts/w2/w2.4/scripts/start-scanner-process.sh` show the starting side.

## What W2 asks of W6

- Keep one writer for `bin/serve-app.sh`: take the patch's two changes into `w6/serve-guard`'s version (the file instead of the export; the `env -u`), or tell W2 the shape you prefer and W2 will follow.
- Add the scanner process to the CI app job and to deploy-1 as its OWN service (a separate container, or a distinct uid with `hidepid=2`): see `docs/RUN-THE-BUILD.md`, "The scanner is its own service". In the local rig the two share one OS user, which is the rig's stated exemption; deploy must not.

## Reading W2 proceeds on

The rig keeps applying the patch to the archived script until W6's version carries it. Nothing in W2's tree depends on W6's answer.
