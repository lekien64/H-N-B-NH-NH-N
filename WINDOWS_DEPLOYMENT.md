# Windows deployment notes

## Runtime prerequisites

SoHenBN targets .NET Framework 4.8 and x64. On Windows 10/11 x64, install:

1. .NET Framework 4.8 (Windows 10 may already include it; enable/install it if missing).
2. Microsoft Visual C++ Redistributable 2015-2022 (x64), required by the CefSharp native Chromium runtime.

Official Microsoft download:
https://aka.ms/vs/17/release/vc_redist.x64.exe

The redistributable is a machine prerequisite. Do not copy individual VC runtime DLLs from another computer into the application folder.

## Packaging checks

The Release output must be distributed as a complete folder/ZIP, not as SoHenBN.exe alone. Verify that the output contains the CefSharp managed assemblies, CefSharp.Core.Runtime.dll, CefSharp.BrowserSubprocess.exe, libcef.dll, chrome_elf.dll, icudtl.dat, resources.pak, and the locales directory.

The project enables CopyLocalLockFileAssemblies so transitive NuGet runtime dependencies are copied into the build output.

## Startup diagnostics

If Chromium initialization fails, SoHenBN displays the exception and writes the full diagnostic to:

%LOCALAPPDATA%\PatientAppointmentManager\Logs\startup-error.log

Send this log with the Windows version when reporting a startup failure.
