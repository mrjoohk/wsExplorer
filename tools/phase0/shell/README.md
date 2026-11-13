# Shell Phase 0 prepared sources

Status: source prepared; build and native operation scenarios have not been run.

`ShellFixtureScenario.RunAsync` creates a GUID fixture with a marker below an explicitly supplied parent. It exercises directory creation, copy, rename and same-volume move through IFileOperation and checks SHA-256 content. It retains the fixture. It does not test recycle, cross-volume behavior, collisions, cancellation during changes, ownership/focus, or leaks, and cannot establish P0-02/P0-03 acceptance by itself.

The product adapter always rejects recycle. No filesystem copy/move/delete fallback exists.

Official ABI references: [IFileOperation](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ifileoperation), [progress sink](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ifileoperationprogresssink), [PerformOperations](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperation-performoperations), [GetAnyOperationsAborted](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperation-getanyoperationsaborted), [STA](https://learn.microsoft.com/en-us/windows/win32/com/single-threaded-apartments).

All COM interface methods preserve HRESULT, including unused vtable slots. Actual destination paths come from Post callbacks. Missing or ambiguous item evidence remains Indeterminate; native S_OK alone is insufficient. A dedicated Dispatcher STA owns COM objects and releases them after Unadvise. Runtime disposal requests shutdown; the composition owner must dispose it after outstanding work completes.

Terminal Post mapping accepts `COPYENGINE_S_DONT_PROCESS_CHILDREN` (`0x00270008`) only for Move/Rename with a reported actual destination, as observed in the same-volume native fixture. This is a child-processing information code, not a skipped move. `COPYENGINE_S_USER_IGNORED` (`0x00270005`) maps to Skipped; pending and unknown positive codes remain Indeterminate. Definitions: [Microsoft SDK sherrors.h](https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/um/sherrors.h); semantics: [ITransferSource::RenameItem](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-itransfersource-renameitem). This mapping does not establish cross-volume support or recycle safety.
