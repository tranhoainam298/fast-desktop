# Isolated IPC stress harness (no GUI)

Run from the repository root using the pinned .NET 10 SDK:

    dotnet run --project tests/IpcStressHarness/IpcStressHarness.csproj -c Release

This harness links the current production IpcBridge.cs, substitutes only a fake DesktopController (delays/records calls; never performs desktop work), and drives the real IPC request handler on a random locally scoped named pipe. It does not start the real daemon, invoke native input, or change user state. It uses reflection to access the request handler and slot semaphore; changes to the internal test seam may require updating the harness. Expected conditions include single-consumer execution, exactly-once fixture calls, expiry before start, uncertain outcome after start, disconnect prevention, duplicate JSON rejection, and slot recovery. This is not an actual live GUI or cross-account/remote security test. An inconclusive split-trailing-frame receipt is reported separately instead of treated as proven.