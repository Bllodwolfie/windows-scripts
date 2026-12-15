# ClearEventLogs

Atomically backs up each enabled, non-empty Windows event log to `.evtx` and clears it in a single `wevtutil cl <LogName> /bu:<BackupPath>` operation so no events are lost between backup and clear.

## Usage

Run as Administrator:
```powershell
.\ClearEventLogs.ps1
```
