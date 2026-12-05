Run the checks on Windows with the .NET 8 desktop runtime (or a newer SDK):

```powershell
dotnet run --project Tests/SshCapture.Tests/SshCapture.Tests.csproj
```

The integration fixture uses Python and `paramiko` to start an SSH server bound to
127.0.0.1 on a free port. It simulates candump and cansend; it never accesses a real
CAN interface or uses the user's SSH credentials. The fixture process is stopped
after the checks.

The suite includes 120,003-frame streams, repeated SSH key exchanges, repeated
device-info requests while receiving more than 10,000 frames, split sudo prompts,
passwordless sudo with rejection of unsolicited password input, and preservation
of the server's disconnect reason.

When the analyzer is running, use isolated build outputs to avoid its executable lock:

```powershell
dotnet run --project Tests/SshCapture.Tests/SshCapture.Tests.csproj --artifacts-path artifacts/ssh-race-checks
```

Parser, assembly, connection-option schema, and address-discovery checks can also
run without Python:

```powershell
dotnet run --project Tests/SshCapture.Tests/SshCapture.Tests.csproj -- --unit-only
```
