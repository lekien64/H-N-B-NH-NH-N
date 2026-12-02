# SQLite process-crash harness

This harness validates SQLite process-crash recovery independently of the production
bootstrap importer. It uses disposable synthetic databases in the current user's
temporary directory and tests both DELETE-journal and WAL modes.

## What the test proves

- A child process opens a real SQLite transaction.
- The child inserts an uncommitted marker and only then writes a ready file containing
  its PID.
- The child blocks without committing or rolling back.
- The parent verifies the PID and that the child is still alive, then terminates it.
- A fresh connection reopens the database and checks integrity plus committed/uncommitted
  row visibility.

A PASS is evidence for this isolated SQLite crash scenario on the runner OS and
SQLite/System.Data.SQLite version. It does not prove that
SyncBootstrapStagingImporter.Activate was interrupted during its live transaction.
It does not test power loss, Windows 7, storage-controller behavior, or real patient data.

## Run locally

On Windows with the .NET Framework 4.8 targeting pack and runtime installed:

```powershell
msbuild tests/SqliteCrashHarness/SqliteCrashHarness.csproj /restore /p:Configuration=Release
& .\tests\SqliteCrashHarness\bin\Release\net48\SqliteCrashHarness.exe
```

The harness deletes only its own uniquely named temporary test directory after each case.
Do not point it at the application's database.
