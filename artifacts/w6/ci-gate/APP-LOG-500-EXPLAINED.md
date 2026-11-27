# The one 500 in the served app's log (ledger-mode run on main's app)

One request in the whole run made the app log a `fail:` line. The stack (excerpt of the app log, paths replaced):

```
fail: Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware[1]
      An unhandled exception has occurred while executing the request.
      System.ArgumentException: Argon2 needs a password set (Parameter 'password')
         at Konscious.Security.Cryptography.Argon2..ctor(Byte[] password) in C:\projects\konscious-security-cryptography\Konscious.Security.Cryptography.Argon2\Argon2.cs:line 22
         at Konscious.Security.Cryptography.Argon2id..ctor(Byte[] password) in C:\projects\konscious-security-cryptography\Konscious.Security.Cryptography.Argon2\Argon2id.cs:line 13
         at Portico.Api.Infrastructure.Auth.Argon2idPasswordHasher.Derive(String password, Byte[] salt, Int32 memoryKib, Int32 iterations, Int32 parallelism, Int32 length) in <home>/Downloads/portico-b
         at Portico.Api.Infrastructure.Auth.Argon2idPasswordHasher.Verify(String password, String storedHash) in <repo>/src/Portico.Api
         at Portico.Api.Features.Auth.StaffAuthEndpoints.LoginAsync(LoginRequest body, HttpContext ctx, RequestDb db, AuditWriter audit, SessionContext session, IPasswordHasher hasher, DummyPasswordHash dummy, 
         at Microsoft.AspNetCore.Http.RequestDelegateFactory.<TaskOfTToValueTaskOfObject>g__ExecuteAwaited|92_0[T](Task`1 task)
         at Portico.Api.Infrastructure.ApiRouting.<>c.<<MapApiGroup>b__0_1>d.MoveNext() in <repo>/src/Portico.Api/Infrastructure/Http/A
      --- End of stack trace from previous location ---
         at Microsoft.AspNetCore.Http.RequestDelegateFactory.<ExecuteValueTaskOfObject>g__ExecuteAwaited|130_0(ValueTask`1 valueTask, HttpContext httpContext, JsonTypeInfo`1 jsonTypeInfo)
         at Microsoft.AspNetCore.Http.RequestDelegateFactory.<>c__DisplayClass102_2.<<HandleRequestBodyAndCompileRequestDelegateForJson>b__2>d.MoveNext()
      --- End of stack trace from previous location ---
         at Portico.Api.Infrastructure.Session.SessionContextMiddleware.InvokeAsync(HttpContext ctx, NpgsqlDataSource dataSource, RequestDb db, SessionContext session) in <home>/Downloads/portico-build
         at Microsoft.AspNetCore.Authentication.AuthenticationMiddleware.Invoke(HttpContext context)
         at Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddlewareImpl.<Invoke>g__Awaited|10_0(ExceptionHandlerMiddlewareImpl middleware, HttpContext context, Task task)
```

(Verbatim from the app log; repository and home paths replaced, long lines cut at 210 characters.)

**What it is.** The empty-password 500. The SURFACE PROBE for `api:staff-auth` (`tests/fixtures/surfaces.ts`, `api('POST', '/api/auth/staff/login')`)
sends an empty JSON body `{}`; the handler reaches the password hasher with a null password and the hasher throws. `SessionContextMiddleware.InvokeAsync` is on
the stack only because every request runs inside it (one transaction per request); it is not the cause.

**Why the run still passed.** The probe only asks "does this route exist": a 5xx counts as present (`classifyApiProbe`: a broken surface must fail,
never skip), and the probe does not assert the status. The authz matrix cell for the same route sends a real body (`{ email, password: 'wrong' }`)
and gets its 401, so no assertion saw the 500.

**Product defect, already fixed elsewhere.** The empty-password 500 is fixed on branch `w1.1b` (37e68f0) and lands when W1.1b merges; the line disappears
from the log then. No action here.
