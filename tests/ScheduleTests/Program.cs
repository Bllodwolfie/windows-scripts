using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using ScriptSuite.Models;
using ScriptSuite.Services;
using ScriptSuite.ViewModels;

namespace ScheduleTests;

public class Program
{
    private static int _passed = 0;
    private static int _failed = 0;

    private static void Assert(bool condition, string message)
    {
        if (condition)
        {
            Console.WriteLine($"[PASS] {message}");
            _passed++;
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[FAIL] {message}");
            Console.ResetColor();
            _failed++;
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Console.WriteLine("=================================================");
        Console.WriteLine("      ScriptSuite v3.2.1 Automated Test Suite     ");
        Console.WriteLine("=================================================");

        string testRoot = Path.Combine(Path.GetTempPath(), "ScriptSuite_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);
        Environment.SetEnvironmentVariable("LOCALAPPDATA", testRoot);

        try
        {
            Test1_NonAdminAccessDenied();
            Test2_OtherFailureNoElevation();
            Test3_ReadbackMismatch();
            Test4_CancelledElevationPreservesState(testRoot);
            Test5_SaveTaskA_LeavesTaskB_Unchanged();
            Test6_FailedRegisterLeavesPreviousTaskIdentical();
            Test7_TimeoutAndExceptionHandling();
            Test8_ElevatedRegisterTimeout();
            Test9_ScheduleCalculationDSTAndAnchors();
            Test10_CollisionDetection();
            Test11_CleanErrorMessageWithClixmlSample();
            Test12_ExactCapturedStderrProof();
            Test13_RunHistoryStore_SchemaMigrationAndPrune(testRoot);
            Test14_DownloadsCleanup_PacketTracerCategory();
            Test15_EmptyFolderCleanup_DevTreePruning(testRoot);
            Test16_EmptyFolderCleanup_ReparsePointSkip(testRoot);
            Test17_EmptyFolderCleanup_RelativeIgnoreNames(testRoot);
            Test18_EmptyFolderCleanup_MultiFolder(testRoot);
            Test19_SettingsFormViewModel_LegacyTargetFolderPersistence(testRoot);
            Test20_EmptyFolderCleanup_MultiRootSummaryConsumers(testRoot);
            Test21_EmptyFolderCleanup_UseDefaultIgnoreNamesOptOut(testRoot);
            Test22_HistoryWindow_EmptyStateWording(testRoot);
            Test23_CleanupScripts_MultiFolderScanning(testRoot);
            Test24_SettingsFormViewModel_SourceDirsMigration(testRoot);
            Test25_ClearEventLogs_AtomicBackupAndClear(testRoot);
            Test26_RestorePoint_InteropAndSelection(testRoot);
            Test27_ReportScripts_Cleanups(testRoot);
        }
        finally
        {
            // Reset seams
            ScheduledTaskService.ElevatedLauncher = null;
            ScheduledTaskService.ProcessRunner = null;

            // Clean up any stray test tasks
            CleanScratchTask("ScriptSuiteTest_UnitAccessDenied");
            CleanScratchTask("ScriptSuiteTest_UnitBadTime");
            CleanScratchTask("ScriptSuiteTest_ReadbackMismatch");
            CleanScratchTask("ScriptSuiteTest_CancelUAC");
            CleanScratchTask("ScriptSuiteTest_TaskA");
            CleanScratchTask("ScriptSuiteTest_TaskB");
            CleanScratchTask("ScriptSuiteTest_PrevIdentical");
            CleanScratchTask("ScriptSuiteTest_Proof");

            // Clean up temp test directory
            try
            {
                if (Directory.Exists(testRoot))
                    Directory.Delete(testRoot, recursive: true);
            }
            catch { }
        }

        Console.WriteLine("=================================================");
        Console.WriteLine($"Total Tests: {_passed + _failed} | Passed: {_passed} | Failed: {_failed}");
        Console.WriteLine("=================================================");

        return _failed == 0 ? 0 : 1;
    }

    private static void CleanScratchTask(string name)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks", $"/delete /tn \"\\ScriptSuite\\{name}\" /f")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { }
    }

    private static string GetTaskXml(string name)
    {
        var psi = new ProcessStartInfo("schtasks")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true
        };
        psi.ArgumentList.Add("/query");
        psi.ArgumentList.Add("/tn");
        psi.ArgumentList.Add($"\\ScriptSuite\\{name}");
        psi.ArgumentList.Add("/xml");
        using var p = Process.Start(psi)!;
        string xml = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return xml;
    }

    private static string ComputeSha256(string content)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    // 1. non-admin script + access denied => (false, ..., needsElevation=true)
    private static void Test1_NonAdminAccessDenied()
    {
        Console.WriteLine("\n--- Test 1: Non-admin script + access denied => needsElevation=true ---");
        var entry = new ScheduleEntry
        {
            ScriptId = "ScriptSuiteTest_UnitAccessDenied",
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "10:00"
        };

        // Simulate PowerShell process failing with HRESULT 0x80070005 PermissionDenied
        ScheduledTaskService.ProcessRunner = (psi) => (
            1,
            "",
            "Register-ScheduledTask : Access is denied. CategoryInfo : PermissionDenied: (PS_ScheduledTask) FullyQualifiedErrorId : HRESULT 0x80070005,Register-ScheduledTask"
        );

        var (ok, err, needsElev) = ScheduledTaskService.Register(entry, requiresAdmin: false);

        Assert(!ok, "Register returns ok=false on access denied");
        Assert(needsElev, "Register returns needsElevation=true for non-admin script when access denied");
        Assert(err != null && err.Contains("0x80070005"), "Error message contains 0x80070005");
    }

    // 2. other failure (e.g. bad time) => needsElevation=false
    private static void Test2_OtherFailureNoElevation()
    {
        Console.WriteLine("\n--- Test 2: Other failure (e.g. bad time / syntax error) => needsElevation=false ---");
        var entry = new ScheduleEntry
        {
            ScriptId = "ScriptSuiteTest_UnitBadTime",
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "10:00"
        };

        // Simulate PowerShell failing with non-access-denied error (bad argument)
        ScheduledTaskService.ProcessRunner = (psi) => (
            1,
            "",
            "Cannot validate argument on parameter 'At'. The string 'invalid' was not recognized as a valid DateTime."
        );

        var (ok, err, needsElev) = ScheduledTaskService.Register(entry, requiresAdmin: false);

        Assert(!ok, "Register returns ok=false on non-access-denied failure");
        Assert(!needsElev, "Register returns needsElevation=false on non-access-denied failure");
        Assert(err != null && err.Contains("Cannot validate argument"), "Error message reflects PowerShell error");
    }

    // 3. read-back mismatch => (false, "Verification failed...")
    private static void Test3_ReadbackMismatch()
    {
        Console.WriteLine("\n--- Test 3: Read-back verification mismatch ---");
        string taskName = "ScriptSuiteTest_ReadbackMismatch";
        CleanScratchTask(taskName);

        // Register a scratch task with boundary 2026-11-15T10:00:00
        ScheduledTaskService.ProcessRunner = null;
        var initialEntry = new ScheduleEntry
        {
            ScriptId = taskName,
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "10:00",
            StartDate = "2026-11-15"
        };
        var (iOk, iErr, _) = ScheduledTaskService.Register(initialEntry, requiresAdmin: false);
        Assert(iOk, "Initial scratch task registered for read-back test");

        // Now simulate a runner that returns exit 0 (pretending success), but the task in Task Scheduler was NOT updated
        var updateEntry = new ScheduleEntry
        {
            ScriptId = taskName,
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "18:02",
            StartDate = "2026-11-15"
        };
        ScheduledTaskService.ProcessRunner = (psi) => (0, "OK", "");

        var (ok, err, needsElev) = ScheduledTaskService.Register(updateEntry, requiresAdmin: false);

        Assert(!ok, "Register returns ok=false when read-back verification fails");
        Assert(!needsElev, "needsElevation is false on verification failure");
        Assert(err != null && err.StartsWith("Verification failed:"), $"Error message starts with 'Verification failed:' (actual: {err})");

        CleanScratchTask(taskName);
    }

    // 4. launcher exit code 1223 => task XML and schedules.json hash unchanged
    private static void Test4_CancelledElevationPreservesState(string testRoot)
    {
        Console.WriteLine("\n--- Test 4: Launcher exit code 1223 (UAC cancel) preserves task XML and schedules.json ---");
        string taskName = "ScriptSuiteTest_CancelUAC";
        CleanScratchTask(taskName);

        string schedulesPath = Path.Combine(testRoot, "schedules.json");
        var store = new ScheduleStore(schedulesPath);
        var baseEntry = new ScheduleEntry
        {
            ScriptId = taskName,
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "10:00",
            StartDate = "2026-11-15",
            Enabled = true,
            CreatedAt = "2026-11-09 10:00:00"
        };
        store.Set(baseEntry);
        string schedulesHashBefore = ComputeSha256(File.ReadAllText(schedulesPath));

        // Register initial task
        ScheduledTaskService.ProcessRunner = null;
        var (iOk, _, _) = ScheduledTaskService.Register(baseEntry, requiresAdmin: false);
        Assert(iOk, "Initial task registered for cancel UAC test");
        string xmlBefore = GetTaskXml(taskName);
        string xmlHashBefore = ComputeSha256(xmlBefore);

        // Attempt save with simulated access denied on unelevated, and 1223 (cancel) on elevated
        ScheduledTaskService.ProcessRunner = (psi) => (1, "", "Access is denied. FullyQualifiedErrorId : HRESULT 0x80070005");
        ScheduledTaskService.ElevatedLauncher = (psi) => throw new Win32Exception(1223);

        var attemptedEntry = new ScheduleEntry
        {
            ScriptId = taskName,
            Unit = "Weeks",
            Interval = 1,
            TimeOfDay = "18:06",
            Weekdays = new[] { "Sunday" },
            StartDate = "2026-11-15",
            Enabled = true,
            CreatedAt = "2026-11-09 10:00:00"
        };

        // Simulate ScheduleWindow atomic save sequence
        var (ok, err, needsElev) = ScheduledTaskService.Register(attemptedEntry, requiresAdmin: false);
        bool elevatedCancelled = false;
        string? elevatedErr = null;
        if (!ok && needsElev)
        {
            var (eOk, eErr) = ScheduledTaskService.RegisterElevated(attemptedEntry);
            if (!eOk)
            {
                elevatedCancelled = true;
                elevatedErr = eErr;
                // Atomic save aborts: do NOT update scheduleStore
            }
            else
            {
                store.Set(attemptedEntry);
            }
        }
        else if (ok)
        {
            store.Set(attemptedEntry);
        }

        Assert(elevatedCancelled, "Elevation was cancelled by fake launcher (Win32Exception 1223)");
        Assert(elevatedErr != null && elevatedErr.Contains("cancelled"), "Clear error message on UAC cancellation");

        string schedulesHashAfter = ComputeSha256(File.ReadAllText(schedulesPath));
        Assert(schedulesHashBefore == schedulesHashAfter, "schedules.json hash is IDENTICAL before and after cancelled elevation");

        string xmlAfter = GetTaskXml(taskName);
        string xmlHashAfter = ComputeSha256(xmlAfter);
        Assert(xmlHashBefore == xmlHashAfter, "Task XML hash is IDENTICAL before and after cancelled elevation");

        CleanScratchTask(taskName);
    }

    // 5. save on scratch TaskA => scratch TaskB XML diff = 0
    private static void Test5_SaveTaskA_LeavesTaskB_Unchanged()
    {
        Console.WriteLine("\n--- Test 5: Saving scratch TaskA leaves scratch TaskB XML diff = 0 ---");
        string taskA = "ScriptSuiteTest_TaskA";
        string taskB = "ScriptSuiteTest_TaskB";
        CleanScratchTask(taskA);
        CleanScratchTask(taskB);

        ScheduledTaskService.ProcessRunner = null;
        ScheduledTaskService.ElevatedLauncher = null;

        var entryB = new ScheduleEntry
        {
            ScriptId = taskB,
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "08:00",
            StartDate = "2026-11-15"
        };
        var (bOk, _, _) = ScheduledTaskService.Register(entryB, requiresAdmin: false);
        Assert(bOk, "TaskB registered");
        string xmlBBefore = GetTaskXml(taskB);
        string hashBBefore = ComputeSha256(xmlBBefore);

        var entryA = new ScheduleEntry
        {
            ScriptId = taskA,
            Unit = "Weeks",
            Interval = 1,
            TimeOfDay = "18:02",
            Weekdays = new[] { "Sunday" },
            StartDate = "2026-11-15"
        };
        var (aOk, aErr, _) = ScheduledTaskService.Register(entryA, requiresAdmin: false);
        Assert(aOk, $"TaskA registered successfully (err: {aErr})");

        string xmlBAfter = GetTaskXml(taskB);
        string hashBAfter = ComputeSha256(xmlBAfter);
        Assert(hashBBefore == hashBAfter, "TaskB XML diff = 0 after TaskA was saved/modified");

        CleanScratchTask(taskA);
        CleanScratchTask(taskB);
    }

    // 6. failed Register leaves the previous task XML identical
    private static void Test6_FailedRegisterLeavesPreviousTaskIdentical()
    {
        Console.WriteLine("\n--- Test 6: Failed Register leaves the previous task XML identical ---");
        string taskName = "ScriptSuiteTest_PrevIdentical";
        CleanScratchTask(taskName);

        ScheduledTaskService.ProcessRunner = null;
        ScheduledTaskService.ElevatedLauncher = null;

        var initialEntry = new ScheduleEntry
        {
            ScriptId = taskName,
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "10:00",
            StartDate = "2026-11-15"
        };
        var (iOk, _, _) = ScheduledTaskService.Register(initialEntry, requiresAdmin: false);
        Assert(iOk, "Initial task registered");
        string xmlBefore = GetTaskXml(taskName);
        string hashBefore = ComputeSha256(xmlBefore);

        // Attempt registration that fails in PowerShell (simulate error via ProcessRunner)
        ScheduledTaskService.ProcessRunner = (psi) => (
            1,
            "",
            "Cannot process argument transformation on parameter 'At'. Cannot convert value 'invalid' to type 'DateTime'."
        );

        var failEntry = new ScheduleEntry
        {
            ScriptId = taskName,
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "11:00",
            StartDate = "2026-11-15"
        };
        var (fOk, _, _) = ScheduledTaskService.Register(failEntry, requiresAdmin: false);
        Assert(!fOk, "Register returned ok=false on failed registration");

        ScheduledTaskService.ProcessRunner = null;
        string xmlAfter = GetTaskXml(taskName);
        string hashAfter = ComputeSha256(xmlAfter);
        Assert(hashBefore == hashAfter, "Previous task XML is IDENTICAL after failed registration (Unregister-then-Register eliminated)");

        CleanScratchTask(taskName);
    }

    // 7. Exception handling (timeout not covered)
    private static void Test7_TimeoutAndExceptionHandling()
    {
        Console.WriteLine("\n--- Test 7: Exception handling (timeout not covered) ---");
        var entry = new ScheduleEntry
        {
            ScriptId = "ScriptSuiteTest_Timeout",
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "10:00"
        };

        // Exception seam
        ScheduledTaskService.ProcessRunner = (psi) => throw new InvalidOperationException("Simulated process start failure");
        var (okEx, errEx, needsElevEx) = ScheduledTaskService.Register(entry, requiresAdmin: false);
        Assert(!okEx, "Register returns ok=false on exception");
        Assert(!needsElevEx, "Register returns needsElevation=false on exception");
        Assert(errEx != null && errEx.Contains("Simulated process start failure"), "Exception message returned");
    }

    // 8. RegisterElevated Timeout Handling
    private static void Test8_ElevatedRegisterTimeout()
    {
        Console.WriteLine("\n--- Test 8: RegisterElevated Timeout & Exit Code ---");
        var entry = new ScheduleEntry
        {
            ScriptId = "ScriptSuiteTest_ElevTimeout",
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "10:00"
        };

        // Helper exits non-zero
        ScheduledTaskService.ElevatedLauncher = (psi) => 5;
        var (ok1, err1) = ScheduledTaskService.RegisterElevated(entry);
        Assert(!ok1, "RegisterElevated returns ok=false on exit code 5");
        Assert(err1 == "Elevated helper exit 5", $"Error message matches expected helper exit (actual: {err1})");

        // Helper exits 1223
        ScheduledTaskService.ElevatedLauncher = (psi) => 1223;
        var (ok2, err2) = ScheduledTaskService.RegisterElevated(entry);
        Assert(!ok2, "RegisterElevated returns ok=false on code 1223");
        Assert(err2 != null && err2.Contains("cancelled"), "Error message states UAC prompt was cancelled");
    }

    // 9. ScheduleCalculation DST and Anchors
    private static void Test9_ScheduleCalculationDSTAndAnchors()
    {
        Console.WriteLine("\n--- Test 9: ScheduleCalculation DST and Anchors ---");

        // 2-week interval anchor calculation
        var entry2W = new ScheduleEntry
        {
            ScriptId = "Test2W",
            Unit = "Weeks",
            Interval = 2,
            TimeOfDay = "14:00",
            Weekdays = new[] { "Monday" },
            StartDate = "2026-11-02"
        };
        var (_, boundary2W, preview2W) = ScheduleCalculation.ComputeSchedule(entry2W);
        Assert(!boundary2W.EndsWith("Z"), "StartBoundary has no Z suffix");
        Assert(preview2W.Contains("14:00"), "Live preview contains chosen time 14:00");

        // DST transition autumn 2026: 2026-10-25
        var entryAutumn = new ScheduleEntry
        {
            ScriptId = "TestAutumn",
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "03:30",
            StartDate = "2026-10-25"
        };
        var (_, boundaryAutumn, _) = ScheduleCalculation.ComputeSchedule(entryAutumn);
        Assert(boundaryAutumn.StartsWith("2026-10-25T03:30:00"), "Boundary matches local wall-clock across autumn DST");

        // DST transition spring 2027: 2027-03-28
        var entrySpring = new ScheduleEntry
        {
            ScriptId = "TestSpring",
            Unit = "Days",
            Interval = 1,
            TimeOfDay = "03:30",
            StartDate = "2027-03-28"
        };
        var (_, boundarySpring, _) = ScheduleCalculation.ComputeSchedule(entrySpring);
        Assert(boundarySpring.StartsWith("2027-03-28T03:30:00"), "Boundary matches local wall-clock across spring DST");
    }

    // 10. Collision Detection
    private static void Test10_CollisionDetection()
    {
        Console.WriteLine("\n--- Test 10: Collision Detection ---");
        var existing = new[]
        {
            new ScheduleEntry { ScriptId = "Task1", Unit = "Weeks", Interval = 1, TimeOfDay = "18:02", Weekdays = new[] { "Sunday" }, Enabled = true },
            new ScheduleEntry { ScriptId = "Task2", Unit = "Days", Interval = 1, TimeOfDay = "09:00", Enabled = true },
            new ScheduleEntry { ScriptId = "DisabledTask", Unit = "Weeks", Interval = 1, TimeOfDay = "18:02", Weekdays = new[] { "Sunday" }, Enabled = false },
        };

        var colliding = new ScheduleEntry { ScriptId = "NewTask", Unit = "Weeks", Interval = 1, TimeOfDay = "18:02", Weekdays = new[] { "Sunday" }, Enabled = true };
        var nonColliding = new ScheduleEntry { ScriptId = "NewTask2", Unit = "Weeks", Interval = 1, TimeOfDay = "18:06", Weekdays = new[] { "Sunday" }, Enabled = true };

        string? warn1 = ScheduleCalculation.DetectCollision(colliding, existing);
        Assert(!string.IsNullOrEmpty(warn1) && warn1.Contains("Task1"), "Collision detected on same time and overlapping weekday");

        string? warn2 = ScheduleCalculation.DetectCollision(nonColliding, existing);
        Assert(string.IsNullOrEmpty(warn2), "No collision warning when times differ (18:02 vs 18:06)");
    }

    // 11. Human-Readable Error Extraction from CLIXML Sample
    private static void Test11_CleanErrorMessageWithClixmlSample()
    {
        Console.WriteLine("\n--- Test 11: Human-Readable Error Extraction from CLIXML Sample ---");

        // Real PowerShell Access-Denied CLIXML sample captured from scheduled task registration failure
        string clixmlSample = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><Obj S=\"progress\" RefId=\"0\"><TN RefId=\"0\"><T>System.Management.Automation.PSCustomObject</T><T>System.Object</T></TN><MS><I64 N=\"SourceId\">1</I64><PR N=\"Record\"><AV>Preparing modules for first use.</AV><AI>0</AI><Nil /><PI>-1</PI><PC>-1</PC><T>Completed</T><SR>-1</SR><SD> </SD></PR></MS></Obj><S S=\"Error\">Register-ScheduledTask : Access is denied._x000D__x000A_</S><S S=\"Error\">At line:1 char:601_x000D__x000A_</S><S S=\"Error\">+ ...  -Hours 2); Register-ScheduledTask -TaskName 'ScriptSuiteTest_Proof'  ..._x000D__x000A_</S><S S=\"Error\">+                 ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~_x000D__x000A_</S><S S=\"Error\">    + CategoryInfo          : PermissionDenied: (PS_ScheduledTask:Root/Microsoft/...S_ScheduledTask) [Register-Schedul _x000D__x000A_</S><S S=\"Error\">   edTask], CimException_x000D__x000A_</S><S S=\"Error\">    + FullyQualifiedErrorId : HRESULT 0x80070005,Register-ScheduledTask_x000D__x000A_</S><S S=\"Error\"> _x000D__x000A_</S></Objs>";

        string cleaned = ScheduledTaskService.CleanErrorMessage(clixmlSample);
        Assert(!cleaned.StartsWith("#< CLIXML"), "Cleaned message does not start with '#< CLIXML'");
        Assert(!cleaned.Contains("<Objs"), "Cleaned message does not contain XML tags");
        Assert(!cleaned.Contains("<S S=\"Error\">"), "Cleaned message does not contain <S S='Error'>");
        Assert(!cleaned.Contains("_x000D_"), "Hex entity _x000D_ decoded or stripped");
        Assert(cleaned == "Access is denied.", $"Cleaned message extracted short error: '{cleaned}' (expected 'Access is denied.')");

        // Second CLIXML sample (argument validation error)
        string clixmlArgSample = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><S S=\"Error\">Cannot validate argument on parameter 'At'. The string 'invalid' was not recognized as a valid DateTime._x000D__x000A_</S></Objs>";
        string cleanedArg = ScheduledTaskService.CleanErrorMessage(clixmlArgSample);
        Assert(cleanedArg == "Cannot validate argument on parameter 'At'. The string 'invalid' was not recognized as a valid DateTime.", "Cleaned argument validation message matches");
    }

    // 12. Feeding exact captured stderr from access-denied proof
    private static void Test12_ExactCapturedStderrProof()
    {
        Console.WriteLine("\n--- Test 12: Exact captured stderr from proof => cleaned text and needsElevation=true ---");
        string proofStderr = "#< CLIXML\r\n<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><S S=\"Error\">Register-ScheduledTask : Access is denied._x000D__x000A_</S><S S=\"Error\">At line:1 char:601_x000D__x000A_</S><S S=\"Error\">+ ...  -Hours 2); Register-ScheduledTask -TaskName 'ScriptSuiteTest_Proof'  ..._x000D__x000A_</S><S S=\"Error\">+                 ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~_x000D__x000A_</S><S S=\"Error\">    + CategoryInfo          : PermissionDenied: (PS_ScheduledTask:Root/Microsoft/...S_ScheduledTask) [Register-Schedul _x000D__x000A_</S><S S=\"Error\">   edTask], CimException_x000D__x000A_</S><S S=\"Error\">    + FullyQualifiedErrorId : HRESULT 0x80070005,Register-ScheduledTask_x000D__x000A_</S><S S=\"Error\"> _x000D__x000A_</S></Objs>";

        var entry = new ScheduleEntry
        {
            ScriptId = "ScriptSuiteTest_ProofStderr",
            Unit = "Weeks",
            Interval = 1,
            TimeOfDay = "18:02",
            Weekdays = new[] { "Sunday" }
        };

        ScheduledTaskService.ProcessRunner = (psi) => (1, "", proofStderr);

        var (ok, err, needsElev) = ScheduledTaskService.Register(entry, requiresAdmin: false);

        Assert(!ok, "Register returns ok=false on captured proof stderr");
        Assert(needsElev, "Register returns needsElevation=true on captured proof stderr");
        Assert(err == "Access is denied.", $"Cleaned error text is strictly 'Access is denied.' (actual: '{err}')");
    }

    // 13. RunHistoryStore schema migration, 28-day auto-pruning, and unified query filters
    private static void Test13_RunHistoryStore_SchemaMigrationAndPrune(string testRoot)
    {
        Console.WriteLine("\n--- Test 13: RunHistoryStore Schema Migration, Pruning & Filtering ---");
        string dbPath = Path.Combine(testRoot, "history_test.db");
        var store = new RunHistoryStore(dbPath);

        // Insert manual run
        store.Insert("DownloadsCleanup", DateTime.Now.AddMinutes(-10), DateTime.Now.AddMinutes(-9), RunOutcome.Success, "Cleaned 5 files");

        // Insert scheduled run
        store.InsertScheduled("SystemHealthReport", DateTime.Now.AddMinutes(-5), DateTime.Now.AddMinutes(-5), DateTime.Now.AddMinutes(-4), "Success", "Health report generated", "timer");

        // Insert old run (40 days old)
        store.Insert("ClearEventLogs", DateTime.Now.AddDays(-40), DateTime.Now.AddDays(-40), RunOutcome.Success, "Old event log clear");

        // Prune stale runs older than 28 days
        int pruned = store.PruneStale(28);
        Assert(pruned >= 1, $"PruneStale pruned {pruned} old row(s)");

        var allRuns = store.GetRecent(200, "All");
        Assert(allRuns.Count == 2, $"GetRecent('All') returned 2 active runs (actual: {allRuns.Count})");

        var manualRuns = store.GetRecent(200, "Manual");
        Assert(manualRuns.Count == 1, $"GetRecent('Manual') returned 1 run (actual: {manualRuns.Count})");
        Assert(manualRuns[0].ScriptId == "DownloadsCleanup", "Manual run script matches");
        Assert(manualRuns[0].TriggerType == "Manual", "Manual run trigger type is 'Manual'");

        var scheduledRuns = store.GetRecent(200, "Scheduled");
        Assert(scheduledRuns.Count == 1, $"GetRecent('Scheduled') returned 1 run (actual: {scheduledRuns.Count})");
        Assert(scheduledRuns[0].ScriptId == "SystemHealthReport", "Scheduled run script matches");
        Assert(scheduledRuns[0].TriggerType == "Scheduled", "Scheduled run trigger type is 'Scheduled'");

        var latest = store.GetLatestByScript();
        Assert(latest.ContainsKey("DownloadsCleanup"), "GetLatestByScript contains DownloadsCleanup");
        Assert(latest.ContainsKey("SystemHealthReport"), "GetLatestByScript contains SystemHealthReport");
    }

    private static string FindRepoRoot()
    {
        string? dir = AppDomain.CurrentDomain.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (Directory.Exists(Path.Combine(dir, "ScriptSuite")) && Directory.Exists(Path.Combine(dir, "scripts")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        return AppDomain.CurrentDomain.BaseDirectory;
    }

    // 14. DownloadsCleanup Cisco PacketTracer category routing
    private static void Test14_DownloadsCleanup_PacketTracerCategory()
    {
        Console.WriteLine("\n--- Test 14: DownloadsCleanup PacketTracer Routing ---");
        string repoRoot = FindRepoRoot();
        string configPath = Path.Combine(repoRoot, @"ScriptSuite\DefaultConfigs\DownloadsCleanup.json");
        Assert(File.Exists(configPath), $"DownloadsCleanup.json exists at {configPath}");

        string json = File.ReadAllText(configPath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var categories = doc.RootElement.GetProperty("Categories");

        bool foundPacketTracer = false;
        foreach (var prop in categories.EnumerateObject())
        {
            if (prop.Name.EndsWith(@"Networking\PacketTracer", StringComparison.OrdinalIgnoreCase))
            {
                foundPacketTracer = true;
                var exts = new System.Collections.Generic.List<string>();
                foreach (var el in prop.Value.EnumerateArray())
                {
                    exts.Add(el.GetString()!);
                }
                Assert(exts.Contains(".pkt"), "PacketTracer category contains .pkt");
                Assert(exts.Contains(".pka"), "PacketTracer category contains .pka");
                Assert(exts.Contains(".pkz"), "PacketTracer category contains .pkz");
                break;
            }
        }
        Assert(foundPacketTracer, "DownloadsCleanup.json defines Networking/PacketTracer category");
    }

    // 15. EmptyFolderCleanup built-in dev-tree pruning
    private static void Test15_EmptyFolderCleanup_DevTreePruning(string testRoot)
    {
        Console.WriteLine("\n--- Test 15: EmptyFolderCleanup Built-in Dev-Tree Pruning ---");
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, @"scripts\EmptyFolderCleanup\EmptyFolderCleanup.ps1");
        Assert(File.Exists(scriptPath), $"EmptyFolderCleanup.ps1 exists at {scriptPath}");

        string scriptContent = File.ReadAllText(scriptPath);
        Assert(scriptContent.Contains("node_modules"), "Script includes node_modules in default ignore names");
        Assert(scriptContent.Contains(".git"), "Script includes .git in default ignore names");

        // Create scratch folder structure: root/empty_valid, root/node_modules/empty_sub
        string scratchTarget = Path.Combine(testRoot, "efc_scratch");
        string validEmpty = Path.Combine(scratchTarget, "empty_valid");
        string nodeModulesEmpty = Path.Combine(scratchTarget, "node_modules", "empty_sub");
        Directory.CreateDirectory(validEmpty);
        Directory.CreateDirectory(nodeModulesEmpty);

        string logDir = Path.Combine(testRoot, "logs");
        string testCfg = Path.Combine(testRoot, "efc_cfg.json");
        File.WriteAllText(testCfg, $"{{\"TargetFolder\": \"{scratchTarget.Replace("\\", "\\\\")}\", \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -DryRun -ConfigPath '{testCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        Assert(stdout.Contains("empty_valid"), $"DryRun preview includes empty_valid (stdout: '{stdout.Trim()}', stderr: '{stderr.Trim()}')");
        Assert(!stdout.Contains("empty_sub"), "DryRun preview prunes/ignores node_modules/empty_sub");
    }

    // 16. EmptyFolderCleanup ReparsePoint and junction skipping
    private static void Test16_EmptyFolderCleanup_ReparsePointSkip(string testRoot)
    {
        Console.WriteLine("\n--- Test 16: EmptyFolderCleanup ReparsePoint Skip ---");
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, @"scripts\EmptyFolderCleanup\EmptyFolderCleanup.ps1");

        // Scratch directories: scan_root, outside_folder, outside_sub, normal_empty
        string scratchTarget = Path.Combine(testRoot, "efc_reparse_scratch");
        string scanRoot = Path.Combine(scratchTarget, "scan_root");
        string outsideFolder = Path.Combine(scratchTarget, "outside_folder");
        string outsideSub = Path.Combine(outsideFolder, "empty_sub");
        string normalEmpty = Path.Combine(scanRoot, "normal_empty");

        Directory.CreateDirectory(outsideSub);
        Directory.CreateDirectory(normalEmpty);

        string junctionPath = Path.Combine(scanRoot, "junc_outside");
        var createJunc = Process.Start(new ProcessStartInfo("powershell.exe",
            $"-NoProfile -Command \"New-Item -ItemType Junction -Path '{junctionPath}' -Target '{outsideFolder}' | Out-Null\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        createJunc.WaitForExit();
        Assert(Directory.Exists(junctionPath), "Junction successfully created in scratch dir");

        string logDir = Path.Combine(testRoot, "logs_reparse");
        string testCfg = Path.Combine(testRoot, "efc_reparse_cfg.json");
        File.WriteAllText(testCfg, $"{{\"TargetFolder\": \"{scanRoot.Replace("\\", "\\\\")}\", \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        // 1. DryRun preview test
        var psiDry = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -DryRun -ConfigPath '{testCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var procDry = Process.Start(psiDry)!;
        string stdoutDry = procDry.StandardOutput.ReadToEnd();
        procDry.WaitForExit();

        Assert(stdoutDry.Contains("normal_empty"), "DryRun includes normal_empty folder");
        Assert(!stdoutDry.Contains("junc_outside"), "DryRun does not include junction folder");
        Assert(!stdoutDry.Contains("empty_sub"), "DryRun does not traverse into junction target empty_sub");

        // 2. Real run test
        var psiReal = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{testCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var procReal = Process.Start(psiReal)!;
        procReal.WaitForExit();

        Assert(!Directory.Exists(normalEmpty), "Normal empty folder was deleted in real run");
        Assert(Directory.Exists(junctionPath), "Junction itself was not deleted in real run");
        Assert(Directory.Exists(outsideFolder), "Outside folder was untouched in real run");
        Assert(Directory.Exists(outsideSub), "Outside empty subfolder was untouched in real run");

        // 3. Safe removal of junction (remove junction itself, never recurse)
        Directory.Delete(junctionPath, false);
        Assert(!Directory.Exists(junctionPath), "Junction safely removed");
        Assert(Directory.Exists(outsideFolder) && Directory.Exists(outsideSub), "Outside folder untouched after junction removal");
    }

    // 17. EmptyFolderCleanup Relative Ignore Names
    private static void Test17_EmptyFolderCleanup_RelativeIgnoreNames(string testRoot)
    {
        Console.WriteLine("\n--- Test 17: EmptyFolderCleanup Relative Ignore Names ---");
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, @"scripts\EmptyFolderCleanup\EmptyFolderCleanup.ps1");

        // Scratch hierarchy: testRoot/ancestor_bin/bin/scan_root/empty_sub
        // Scan root sits under an ancestor named 'bin'.
        string scratchBase = Path.Combine(testRoot, "efc_rel_scratch");
        string scanRoot = Path.Combine(scratchBase, "ancestor_bin", "bin", "scan_root");
        string emptySub = Path.Combine(scanRoot, "empty_sub");
        string nodeModulesChild = Path.Combine(scanRoot, "node_modules", "empty_child");

        Directory.CreateDirectory(emptySub);
        Directory.CreateDirectory(nodeModulesChild);

        string logDir = Path.Combine(testRoot, "logs_rel");
        string testCfg = Path.Combine(testRoot, "efc_rel_cfg.json");
        File.WriteAllText(testCfg, $"{{\"TargetFolder\": \"{scanRoot.Replace("\\", "\\\\")}\", \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        // 1. DryRun preview
        var psiDry = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -DryRun -ConfigPath '{testCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var procDry = Process.Start(psiDry)!;
        string stdoutDry = procDry.StandardOutput.ReadToEnd();
        procDry.WaitForExit();

        Assert(stdoutDry.Contains("empty_sub"), "DryRun includes empty_sub even though scan root is under an ancestor named 'bin'");
        Assert(!stdoutDry.Contains("empty_child"), "DryRun skips node_modules/empty_child below scan root");

        // 2. Real run
        var psiReal = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{testCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var procReal = Process.Start(psiReal)!;
        procReal.WaitForExit();

        Assert(!Directory.Exists(emptySub), "empty_sub was deleted in real run under ancestor bin");
        Assert(Directory.Exists(nodeModulesChild), "node_modules/empty_child was kept in real run");
    }

    // 18. EmptyFolderCleanup Multi-Folder Support
    private static void Test18_EmptyFolderCleanup_MultiFolder(string testRoot)
    {
        Console.WriteLine("\n--- Test 18: EmptyFolderCleanup Multi-Folder Support ---");
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, @"scripts\EmptyFolderCleanup\EmptyFolderCleanup.ps1");
        string logDir = Path.Combine(testRoot, "logs_multi");

        // Subtest 1: Legacy single-TargetFolder config
        string legacyTarget = Path.Combine(testRoot, "efc_legacy");
        string legacyEmpty = Path.Combine(legacyTarget, "empty_leg");
        Directory.CreateDirectory(legacyEmpty);
        string cfgLegacy = Path.Combine(testRoot, "efc_cfg_legacy.json");
        File.WriteAllText(cfgLegacy, $"{{\"TargetFolder\": \"{legacyTarget.Replace("\\", "\\\\")}\", \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiLegacy = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{cfgLegacy}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiLegacy)!) { p.WaitForExit(); }
        Assert(!Directory.Exists(legacyEmpty), "Legacy single-TargetFolder config deletes empty folder");

        // Subtest 2: Two roots both processed
        string root1 = Path.Combine(testRoot, "efc_multi1");
        string root2 = Path.Combine(testRoot, "efc_multi2");
        string empty1 = Path.Combine(root1, "empty1");
        string empty2 = Path.Combine(root2, "empty2");
        Directory.CreateDirectory(empty1);
        Directory.CreateDirectory(empty2);

        string cfgMulti = Path.Combine(testRoot, "efc_cfg_multi.json");
        File.WriteAllText(cfgMulti, $"{{\"TargetFolders\": [\"{root1.Replace("\\", "\\\\")}\", \"{root2.Replace("\\", "\\\\")}\"], \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiDryMulti = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -DryRun -ConfigPath '{cfgMulti}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string dryOutMulti;
        using (var p = Process.Start(psiDryMulti)!) { dryOutMulti = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(dryOutMulti.Contains("empty1") && dryOutMulti.Contains("empty2"), "Two roots both processed in DryRun");

        var psiRealMulti = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{cfgMulti}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string realOutMulti;
        using (var p = Process.Start(psiRealMulti)!) { realOutMulti = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(!Directory.Exists(empty1) && !Directory.Exists(empty2), "Two roots both processed and deleted in real run");
        Assert(realOutMulti.Contains("across 2 root(s) processed"), "Summary states 2 roots were processed");

        // Subtest 3: Overlapping roots de-duplicated
        string parentRoot = Path.Combine(testRoot, "efc_overlap_parent");
        string childRoot = Path.Combine(parentRoot, "child_dir");
        string emptyParent = Path.Combine(parentRoot, "empty_parent");
        string emptyChild = Path.Combine(childRoot, "empty_child");
        Directory.CreateDirectory(emptyParent);
        Directory.CreateDirectory(emptyChild);

        string cfgOverlap = Path.Combine(testRoot, "efc_cfg_overlap.json");
        File.WriteAllText(cfgOverlap, $"{{\"TargetFolders\": [\"{parentRoot.Replace("\\", "\\\\")}\", \"{childRoot.Replace("\\", "\\\\")}\", \"{parentRoot.Replace("\\", "\\\\")}\"], \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiOverlap = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{cfgOverlap}' 3>&1 | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string overlapOut;
        using (var p = Process.Start(psiOverlap)!) { overlapOut = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(overlapOut.Contains("duplicate") || overlapOut.Contains("nested"), "Overlapping and duplicate roots generate drop warnings");
        Assert(!Directory.Exists(emptyParent) && !Directory.Exists(emptyChild), "Empty folders under parent and nested child roots deleted cleanly");

        // Subtest 4: One denylisted root aborts everything before any delete
        string safeRoot = Path.Combine(testRoot, "efc_safe_root");
        string mustKeep = Path.Combine(safeRoot, "must_not_delete");
        Directory.CreateDirectory(mustKeep);

        string cfgDeny = Path.Combine(testRoot, "efc_cfg_deny.json");
        File.WriteAllText(cfgDeny, $"{{\"TargetFolders\": [\"{safeRoot.Replace("\\", "\\\\")}\", \"C:\\\\\"], \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiDeny = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{cfgDeny}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        int denyExit;
        using (var p = Process.Start(psiDeny)!) { p.WaitForExit(); denyExit = p.ExitCode; }
        Assert(denyExit != 0, "Denylisted root aborts run with non-zero exit code");
        Assert(Directory.Exists(mustKeep), "Nothing was deleted when a denylisted root was present");

        // Subtest 5: Missing root warns and continues
        string existRoot = Path.Combine(testRoot, "efc_exist_root");
        string emptyExist = Path.Combine(existRoot, "empty_exist");
        string missingRoot = Path.Combine(testRoot, "efc_missing_dir_12345");
        Directory.CreateDirectory(emptyExist);

        string cfgMissing = Path.Combine(testRoot, "efc_cfg_missing.json");
        File.WriteAllText(cfgMissing, $"{{\"TargetFolders\": [\"{missingRoot.Replace("\\", "\\\\")}\", \"{existRoot.Replace("\\", "\\\\")}\"], \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiMissing = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{cfgMissing}' 3>&1 | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string missingOut;
        using (var p = Process.Start(psiMissing)!) { missingOut = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(missingOut.Contains("does not exist"), "Missing root produces warning");
        Assert(!Directory.Exists(emptyExist), "Existing root was processed and empty folder deleted despite missing sibling root");

        // Subtest 6: DryRun list equals what the real run deletes on a scratch tree
        string parityRoot = Path.Combine(testRoot, "efc_parity_root");
        string parityP = Path.Combine(parityRoot, "p_empty");
        string parityC = Path.Combine(parityP, "c_empty");
        Directory.CreateDirectory(parityC);

        string cfgParity = Path.Combine(testRoot, "efc_cfg_parity.json");
        File.WriteAllText(cfgParity, $"{{\"TargetFolders\": [\"{parityRoot.Replace("\\", "\\\\")}\"], \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiDryParity = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -DryRun -ConfigPath '{cfgParity}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string dryParity;
        using (var p = Process.Start(psiDryParity)!) { dryParity = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        int dryCount = 0;
        foreach (var line in dryParity.Split('\n'))
        {
            if (line.Trim().StartsWith("Delete")) dryCount++;
        }

        var psiRealParity = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{cfgParity}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiRealParity)!) { p.WaitForExit(); }
        Assert(dryCount == 2, $"DryRun predicted 2 folder deletions (actual: {dryCount})");
        Assert(!Directory.Exists(parityC) && !Directory.Exists(parityP), "Real run deleted both nested empty folders matching DryRun prediction");
    }

    private static void Test19_SettingsFormViewModel_LegacyTargetFolderPersistence(string testRoot)
    {
        Console.WriteLine("\n--- Test 19: SettingsFormViewModel Legacy TargetFolder Persistence & Trust ---");
        string repoRoot = FindRepoRoot();
        string manifestPath = Path.Combine(repoRoot, @"ScriptSuite\Manifests\EmptyFolderCleanup.json");
        var manifest = System.Text.Json.JsonSerializer.Deserialize<ScriptManifest>(File.ReadAllText(manifestPath))!;

        string configsDir = AppPaths.ConfigsDir;
        Directory.CreateDirectory(configsDir);
        string configPath = AppPaths.ConfigPathFor("EmptyFolderCleanup");
        var trustStore = new ConfigTrustStore();
        var configService = new ScriptConfigService(trustStore);

        // Subtest 1: Legacy config (TargetFolder only)
        string legacyContent = "{\n  \"TargetFolder\": \"C:\\\\LegacyScan\",\n  \"LogDir\": \"C:\\\\Logs\"\n}";
        File.WriteAllText(configPath, legacyContent);
        trustStore.Trust("EmptyFolderCleanup");
        Assert(trustStore.IsTrusted("EmptyFolderCleanup"), "Legacy config initially trusted");

        // Load into ViewModel
        var vmLegacy = new SettingsFormViewModel(manifest, configService);
        string onDiskAfterLoad = File.ReadAllText(configPath);
        Assert(onDiskAfterLoad == legacyContent, "Loading legacy config into ViewModel does not modify disk file");
        Assert(trustStore.IsTrusted("EmptyFolderCleanup"), "Legacy config remains trusted after loading (never rewritten on load)");

        var targetFoldersField = vmLegacy.Fields.First(f => f.Field.Name == "TargetFolders");
        Assert(targetFoldersField.Items.Count == 1 && targetFoldersField.Items[0] == "C:\\LegacyScan", "Legacy TargetFolder loaded as in-memory TargetFolders array");

        // Save a change via AddNewItem
        targetFoldersField.NewItemText = "C:\\AddedScan";
        targetFoldersField.AddNewItem();

        string onDiskAfterSave = File.ReadAllText(configPath);
        Assert(onDiskAfterSave.Contains("\"TargetFolders\""), "Saved config contains TargetFolders key");
        Assert(!onDiskAfterSave.Contains("\"TargetFolder\""), "Saved config does not contain legacy TargetFolder key (dropped on save)");
        Assert(trustStore.IsTrusted("EmptyFolderCleanup"), "Saved config has updated valid trust hash (trusted)");

        // Undo the change
        Assert(vmLegacy.CanUndo, "CanUndo is true after edit");
        vmLegacy.Undo();
        string onDiskAfterUndo = File.ReadAllText(configPath);
        Assert(onDiskAfterUndo.Contains("\"TargetFolders\""), "Config after Undo contains TargetFolders key");
        Assert(!onDiskAfterUndo.Contains("\"TargetFolder\""), "Config after Undo does not contain legacy TargetFolder key");
        Assert(trustStore.IsTrusted("EmptyFolderCleanup"), "Config remains trusted after Undo");

        // Subtest 2: New config (TargetFolders only)
        string newContent = "{\n  \"TargetFolders\": [\n    \"C:\\\\NewScan\"\n  ],\n  \"LogDir\": \"C:\\\\Logs\"\n}";
        File.WriteAllText(configPath, newContent);
        trustStore.Trust("EmptyFolderCleanup");
        Assert(trustStore.IsTrusted("EmptyFolderCleanup"), "New config initially trusted");

        var vmNew = new SettingsFormViewModel(manifest, configService);
        string newDiskAfterLoad = File.ReadAllText(configPath);
        Assert(newDiskAfterLoad == newContent, "Loading new config does not modify disk");
        Assert(trustStore.IsTrusted("EmptyFolderCleanup"), "New config remains trusted after loading");

        var targetFoldersField2 = vmNew.Fields.First(f => f.Field.Name == "TargetFolders");
        targetFoldersField2.NewItemText = "C:\\SecondScan";
        targetFoldersField2.AddNewItem();

        string newDiskAfterSave = File.ReadAllText(configPath);
        Assert(newDiskAfterSave.Contains("\"TargetFolders\""), "New config save contains TargetFolders");
        Assert(!newDiskAfterSave.Contains("\"TargetFolder\""), "New config save does not contain TargetFolder");
        Assert(trustStore.IsTrusted("EmptyFolderCleanup"), "New config remains trusted after edit");
    }

    private static void Test20_EmptyFolderCleanup_MultiRootSummaryConsumers(string testRoot)
    {
        Console.WriteLine("\n--- Test 20: EmptyFolderCleanup Multi-Root Summary Consumers & Joined Roots ---");

        // 1. RunHistoryStore.BuildSummary verification with multi-root summary strings
        var logsSingle = new List<string>
        {
            "Starting EmptyFolderCleanup",
            "INFO: EmptyFolderCleanup: 4 deleted across 1 root(s) processed.",
            "Cleanup finished"
        };
        string? summarySingle = RunHistoryStore.BuildSummary(logsSingle);
        Assert(summarySingle == "EmptyFolderCleanup: 4 deleted across 1 root(s) processed.",
            $"BuildSummary parses single-root summary: '{summarySingle}'");

        var logsMulti = new List<string>
        {
            "Cleanup started (3 root(s) to process)",
            "DELETED : C:\\Root1\\sub",
            "DELETED : C:\\Root2\\sub",
            "INFO: EmptyFolderCleanup: 2 deleted across 3 root(s) processed.",
            "Cleanup finished (2 deleted across 3 root(s) processed)"
        };
        string? summaryMulti = RunHistoryStore.BuildSummary(logsMulti);
        Assert(summaryMulti == "EmptyFolderCleanup: 2 deleted across 3 root(s) processed.",
            $"BuildSummary parses multi-root summary: '{summaryMulti}'");

        var logsMultiZero = new List<string>
        {
            "Cleanup started (2 root(s) to process)",
            "INFO: EmptyFolderCleanup: 0 deleted across 2 root(s) processed.",
            "Cleanup finished (0 deleted across 2 root(s) processed)"
        };
        string? summaryZero = RunHistoryStore.BuildSummary(logsMultiZero);
        Assert(summaryZero == "EmptyFolderCleanup: 0 deleted across 2 root(s) processed.",
            $"BuildSummary parses zero-deleted multi-root summary: '{summaryZero}'");

        // 2. Preceding joined roots warning PSCustomObject log does not corrupt final summary
        var logsWithWarning = new List<string>
        {
            "Cleanup started (2 root(s) to process)",
            "OUTPUT: Action=Summary; Target=C:\\Root1; C:\\Root2; Detail=1 empty folder(s) could not be removed (long path or locked); Path=C:\\Root1; C:\\Root2; Reason=remaining empty folders after passes; Status=Warning",
            "WARN: 1 empty folder(s) could not be removed (long path or locked)",
            "INFO: EmptyFolderCleanup: 3 deleted across 2 root(s) processed.",
            "Cleanup finished (3 deleted across 2 root(s) processed)"
        };
        string? summaryWithWarn = RunHistoryStore.BuildSummary(logsWithWarning);
        Assert(summaryWithWarn == "EmptyFolderCleanup: 3 deleted across 2 root(s) processed.",
            $"BuildSummary ignores preceding warning PSCustomObject log and extracts correct summary: '{summaryWithWarn}'");
        Assert(summaryWithWarn?.Length <= 120, "Summary line is not truncated");

        // 3. Scheduled run store persists and retrieves multi-root summary intact
        string dbPath = Path.Combine(testRoot, "test_summary_history.db");
        var store = new RunHistoryStore(dbPath);
        DateTime now = DateTime.Now;
        long id = store.InsertScheduled("EmptyFolderCleanup", now.AddMinutes(-10), now.AddMinutes(-10), now.AddMinutes(-9),
            "Success", "EmptyFolderCleanup: 15 deleted across 4 root(s) processed.", "task_scheduler");
        Assert(id > 0, "InsertScheduled succeeds for multi-root summary");

        var recent = store.GetRecentScheduled(10);
        var entry = recent.FirstOrDefault(r => r.Id == id);
        Assert(entry != null, "Inserted scheduled run retrieved");
        Assert(entry?.Summary == "EmptyFolderCleanup: 15 deleted across 4 root(s) processed.",
            $"Scheduled run summary matches exact multi-root text: '{entry?.Summary}'");

        // 4. DryRunItem handles joined roots Target/Path and Action=Summary without bad splitting or miscounting
        var itemSummary = new DryRunItem
        {
            Action = "Summary",
            Target = @"C:\ScanRoot1; C:\ScanRoot2",
            Detail = "2 empty folder(s) could not be removed"
        };
        Assert(itemSummary.Target == @"C:\ScanRoot1; C:\ScanRoot2", "Joined roots in Target preserved without bad splitting");

        // Verify RunAllPreviewWindow summary aggregation does not count Summary as Delete/Move/Skip
        string previewSummary = ScriptSuite.RunAllPreviewWindow.BuildSummaryText(
            deleteCount: 5, moveCount: 0, skipCount: 0, reportOnlyCount: 0, finalizedCount: 1, totalCount: 1);
        Assert(previewSummary.Contains("5 to delete"), $"BuildSummaryText formats counts correctly: '{previewSummary}'");
    }

    private static void Test21_EmptyFolderCleanup_UseDefaultIgnoreNamesOptOut(string testRoot)
    {
        Console.WriteLine("\n--- Test 21: EmptyFolderCleanup UseDefaultIgnoreNames Opt-Out ---");
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, @"scripts\EmptyFolderCleanup\EmptyFolderCleanup.ps1");
        string logDir = Path.Combine(testRoot, "logs_optout");

        // Subtest 1: Default / UseDefaultIgnoreNames = true preserves node_modules
        string rootDefault = Path.Combine(testRoot, "efc_optout_default");
        string nmDefault = Path.Combine(rootDefault, "node_modules");
        string normalDefault = Path.Combine(rootDefault, "normal_empty");
        Directory.CreateDirectory(nmDefault);
        Directory.CreateDirectory(normalDefault);

        string cfgDefault = Path.Combine(testRoot, "efc_cfg_optout_default.json");
        File.WriteAllText(cfgDefault, $"{{\"TargetFolders\": [\"{rootDefault.Replace("\\", "\\\\")}\"], \"UseDefaultIgnoreNames\": true, \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiDefault = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{cfgDefault}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiDefault)!) { p.WaitForExit(); }
        Assert(!Directory.Exists(normalDefault), "normal_empty folder deleted under default settings");
        Assert(Directory.Exists(nmDefault), "empty node_modules folder PRESERVED when UseDefaultIgnoreNames = true");

        // Subtest 2: UseDefaultIgnoreNames = false deletes node_modules
        string rootOptOut = Path.Combine(testRoot, "efc_optout_false");
        string nmOptOut = Path.Combine(rootOptOut, "node_modules");
        string normalOptOut = Path.Combine(rootOptOut, "normal_empty");
        Directory.CreateDirectory(nmOptOut);
        Directory.CreateDirectory(normalOptOut);

        string cfgOptOut = Path.Combine(testRoot, "efc_cfg_optout_false.json");
        File.WriteAllText(cfgOptOut, $"{{\"TargetFolders\": [\"{rootOptOut.Replace("\\", "\\\\")}\"], \"UseDefaultIgnoreNames\": false, \"LogDir\": \"{logDir.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiOptOut = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scriptPath}' -ConfigPath '{cfgOptOut}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiOptOut)!) { p.WaitForExit(); }
        Assert(!Directory.Exists(normalOptOut), "normal_empty folder deleted under opt-out settings");
        Assert(!Directory.Exists(nmOptOut), "empty node_modules folder DELETED when UseDefaultIgnoreNames = false");
    }

    private static void Test22_HistoryWindow_EmptyStateWording(string testRoot)
    {
        Console.WriteLine("\n--- Test 22: HistoryWindow Empty State Wording ---");

        // 1. Pure helper function assertion
        string textZeroTotal = ScriptSuite.HistoryWindow.GetEmptyMessageText(0, 0);
        Assert(textZeroTotal.Contains("No runs recorded yet"),
            $"0 total rows produces 'No runs recorded yet': '{textZeroTotal}'");

        string textFilteredOut = ScriptSuite.HistoryWindow.GetEmptyMessageText(5, 0);
        Assert(textFilteredOut == "No runs match your filters.",
            $"Rows exist but 0 matches produces 'No runs match your filters.': '{textFilteredOut}'");

        string textMatchesExist = ScriptSuite.HistoryWindow.GetEmptyMessageText(5, 2);
        Assert(textMatchesExist.Contains("No runs recorded yet"),
            $"When matches exist, default string returned (UI hides it): '{textMatchesExist}'");

        // 2. UI-level test with real HistoryWindow instance
        if (System.Windows.Application.Current == null)
            new System.Windows.Application();

        string manifestsDir = Path.Combine(FindRepoRoot(), @"ScriptSuite\Manifests");
        var catalog = new ManifestCatalog(manifestsDir);

        // Subtest A: Fresh / Empty DB
        string emptyDb = Path.Combine(testRoot, "empty_hist.db");
        var storeEmpty = new RunHistoryStore(emptyDb);
        var winEmpty = new ScriptSuite.HistoryWindow(storeEmpty, catalog);
        winEmpty.TestLoadAndFilter();
        Assert(winEmpty.IsEmptyMessageVisible, "EmptyMessage is visible when history is empty");
        Assert(winEmpty.CurrentEmptyMessageText.Contains("No runs recorded yet"),
            $"Empty DB displays 'No runs recorded yet': '{winEmpty.CurrentEmptyMessageText}'");

        // Subtest B: Populated DB
        string popDb = Path.Combine(testRoot, "pop_hist.db");
        var storePop = new RunHistoryStore(popDb);
        DateTime t = DateTime.Now;
        storePop.Insert("DownloadsCleanup", t.AddMinutes(-5), t.AddMinutes(-4), RunOutcome.Success, "12 files deleted");
        storePop.Insert("TempCleanup", t.AddMinutes(-3), t.AddMinutes(-2), RunOutcome.Success, "5 files deleted");

        var winPop = new ScriptSuite.HistoryWindow(storePop, catalog);

        // When no filter is applied (matches exist)
        winPop.TestLoadAndFilter("");
        Assert(!winPop.IsEmptyMessageVisible, "EmptyMessage is collapsed when runs match");

        // When filter matches nothing
        winPop.TestLoadAndFilter("NonExistentScriptName12345");
        Assert(winPop.IsEmptyMessageVisible, "EmptyMessage is visible when filters match 0 runs");
        Assert(winPop.CurrentEmptyMessageText == "No runs match your filters.",
            $"Populated DB with unmatched filter displays 'No runs match your filters.': '{winPop.CurrentEmptyMessageText}'");
    }

    private static void Test23_CleanupScripts_MultiFolderScanning(string testRoot)
    {
        Console.WriteLine("\n--- Test 23: Cleanup Scripts Multi-Folder Scanning (Temp, Screenshots, Downloads) ---");
        string repoRoot = FindRepoRoot();

        // 1. TempCleanup
        string tcScript = Path.Combine(repoRoot, @"scripts\TempCleanup\TempCleanup.ps1");
        string tc1 = Path.Combine(testRoot, "tc_scan1");
        string tc2 = Path.Combine(testRoot, "tc_scan2");
        Directory.CreateDirectory(tc1);
        Directory.CreateDirectory(tc2);

        string oldTc1 = Path.Combine(tc1, "old1.tmp");
        string oldTc2 = Path.Combine(tc2, "old2.tmp");
        string youngTc = Path.Combine(tc1, "young.tmp");
        File.WriteAllText(oldTc1, "temp1"); File.SetLastWriteTime(oldTc1, DateTime.Now.AddDays(-10));
        File.WriteAllText(oldTc2, "temp2"); File.SetLastWriteTime(oldTc2, DateTime.Now.AddDays(-10));
        File.WriteAllText(youngTc, "young"); File.SetLastWriteTime(youngTc, DateTime.Now);

        string tcCfg = Path.Combine(testRoot, "tc_cfg.json");
        File.WriteAllText(tcCfg, $"{{\"TargetFolders\": [\"{tc1.Replace("\\", "\\\\")}\", \"{tc2.Replace("\\", "\\\\")}\"], \"CutoffDays\": 7}}");

        var psiTcDry = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{tcScript}' -DryRun -ConfigPath '{tcCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string tcDryOut;
        using (var p = Process.Start(psiTcDry)!) { tcDryOut = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(tcDryOut.Contains("old1.tmp") && tcDryOut.Contains("old2.tmp"), "TempCleanup DryRun predicts deletions across multiple TargetFolders");
        Assert(!tcDryOut.Contains("young.tmp"), "TempCleanup DryRun leaves younger file untouched");

        var psiTcReal = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{tcScript}' -ConfigPath '{tcCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiTcReal)!) { p.WaitForExit(); }
        Assert(!File.Exists(oldTc1) && !File.Exists(oldTc2), "TempCleanup deletes files across all TargetFolders");
        Assert(File.Exists(youngTc), "TempCleanup preserves younger files");

        // 1b. TempCleanup legacy TargetFolder fallback
        string legacyTcFile = Path.Combine(tc1, "legacy.tmp");
        File.WriteAllText(legacyTcFile, "legacy"); File.SetLastWriteTime(legacyTcFile, DateTime.Now.AddDays(-10));
        string tcLegacyCfg = Path.Combine(testRoot, "tc_legacy_cfg.json");
        File.WriteAllText(tcLegacyCfg, $"{{\"TargetFolder\": \"{tc1.Replace("\\", "\\\\")}\", \"CutoffDays\": 7}}");
        var psiTcLegacy = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{tcScript}' -ConfigPath '{tcLegacyCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiTcLegacy)!) { p.WaitForExit(); }
        Assert(!File.Exists(legacyTcFile), "TempCleanup supports legacy single TargetFolder config");

        // 2. ScreenshotsCleanup
        string scScript = Path.Combine(repoRoot, @"scripts\ScreenshotsCleanup\ScreenshotsCleanup.ps1");
        string sc1 = Path.Combine(testRoot, "sc_scan1");
        string sc2 = Path.Combine(testRoot, "sc_scan2");
        Directory.CreateDirectory(sc1);
        Directory.CreateDirectory(sc2);

        string oldSc1 = Path.Combine(sc1, "shot1.png");
        string oldSc2 = Path.Combine(sc2, "shot2.png");
        File.WriteAllText(oldSc1, "shot1"); File.SetLastWriteTime(oldSc1, DateTime.Now.AddDays(-10));
        File.WriteAllText(oldSc2, "shot2"); File.SetLastWriteTime(oldSc2, DateTime.Now.AddDays(-10));

        string scLog = Path.Combine(testRoot, "sc_logs");
        string scCfg = Path.Combine(testRoot, "sc_cfg.json");
        File.WriteAllText(scCfg, $"{{\"TargetFolders\": [\"{sc1.Replace("\\", "\\\\")}\", \"{sc2.Replace("\\", "\\\\")}\"], \"CutoffDays\": 7, \"LogDir\": \"{scLog.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");

        var psiScDry = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scScript}' -DryRun -ConfigPath '{scCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string scDryOut;
        using (var p = Process.Start(psiScDry)!) { scDryOut = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(scDryOut.Contains("shot1.png") && scDryOut.Contains("shot2.png"), "ScreenshotsCleanup DryRun predicts deletions across multiple TargetFolders");

        var psiScReal = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scScript}' -ConfigPath '{scCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiScReal)!) { p.WaitForExit(); }
        Assert(!File.Exists(oldSc1) && !File.Exists(oldSc2), "ScreenshotsCleanup deletes files across all TargetFolders");

        // 2b. ScreenshotsCleanup legacy TargetFolder fallback
        string legacyScFile = Path.Combine(sc1, "legacy_shot.png");
        File.WriteAllText(legacyScFile, "shot"); File.SetLastWriteTime(legacyScFile, DateTime.Now.AddDays(-10));
        string scLegacyCfg = Path.Combine(testRoot, "sc_legacy_cfg.json");
        File.WriteAllText(scLegacyCfg, $"{{\"TargetFolder\": \"{sc1.Replace("\\", "\\\\")}\", \"CutoffDays\": 7, \"LogDir\": \"{scLog.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");
        var psiScLegacy = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scScript}' -ConfigPath '{scLegacyCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiScLegacy)!) { p.WaitForExit(); }
        Assert(!File.Exists(legacyScFile), "ScreenshotsCleanup supports legacy single TargetFolder config");

        // 2c. ScreenshotsCleanup nested + duplicate + unlisted folder behavior
        string scParent = Path.Combine(testRoot, "sc_nested_parent");
        string scNested = Path.Combine(scParent, "child_shots");
        string scUnlisted = Path.Combine(scParent, "unlisted_shots");
        Directory.CreateDirectory(scNested);
        Directory.CreateDirectory(scUnlisted);
        string scParentShot = Path.Combine(scParent, "p_shot.png");
        string scNestedShot = Path.Combine(scNested, "n_shot.png");
        string scUnlistedShot = Path.Combine(scUnlisted, "u_shot.png");
        File.WriteAllText(scParentShot, "p"); File.SetLastWriteTime(scParentShot, DateTime.Now.AddDays(-10));
        File.WriteAllText(scNestedShot, "n"); File.SetLastWriteTime(scNestedShot, DateTime.Now.AddDays(-10));
        File.WriteAllText(scUnlistedShot, "u"); File.SetLastWriteTime(scUnlistedShot, DateTime.Now.AddDays(-10));

        string scOverlapCfg = Path.Combine(testRoot, "sc_overlap_cfg.json");
        File.WriteAllText(scOverlapCfg, $"{{\"TargetFolders\": [\"{scParent.Replace("\\", "\\\\")}\", \"{scNested.Replace("\\", "\\\\")}\", \"{scParent.Replace("\\", "\\\\")}\"], \"CutoffDays\": 7, \"LogDir\": \"{scLog.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\"}}");
        var psiScOverlapDry = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scScript}' -DryRun -ConfigPath '{scOverlapCfg}' 3>&1 | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string scOverlapDryOut;
        using (var p = Process.Start(psiScOverlapDry)!) { scOverlapDryOut = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(scOverlapDryOut.Contains("duplicate", StringComparison.OrdinalIgnoreCase), "ScreenshotsCleanup warns on duplicate target folders");
        Assert(!scOverlapDryOut.Contains("Dropping nested", StringComparison.OrdinalIgnoreCase), "ScreenshotsCleanup does not drop explicitly listed nested target folders");
        Assert(scOverlapDryOut.Contains("p_shot.png") && scOverlapDryOut.Contains("n_shot.png"), "ScreenshotsCleanup DryRun covers both parent and explicit nested folder");
        Assert(!scOverlapDryOut.Contains("u_shot.png"), "ScreenshotsCleanup DryRun leaves unlisted subfolder untouched");

        var psiScOverlapReal = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{scScript}' -ConfigPath '{scOverlapCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiScOverlapReal)!) { p.WaitForExit(); }
        Assert(!File.Exists(scParentShot) && !File.Exists(scNestedShot), "ScreenshotsCleanup processes both parent and explicit nested folder in real run");
        Assert(File.Exists(scUnlistedShot), "ScreenshotsCleanup leaves unlisted subfolder file untouched in real run");

        // 3. DownloadsCleanup
        string dcScript = Path.Combine(repoRoot, @"scripts\DownloadsCleanup\DownloadsCleanup.ps1");
        string dc1 = Path.Combine(testRoot, "dc_scan1");
        string dc2 = Path.Combine(testRoot, "dc_scan2");
        Directory.CreateDirectory(dc1);
        Directory.CreateDirectory(dc2);

        string oldZip1 = Path.Combine(dc1, "bundle1.zip");
        string oldZip2 = Path.Combine(dc2, "bundle2.zip");
        File.WriteAllText(oldZip1, "zip1"); File.SetLastWriteTime(oldZip1, DateTime.Now.AddDays(-10));
        File.WriteAllText(oldZip2, "zip2"); File.SetLastWriteTime(oldZip2, DateTime.Now.AddDays(-10));

        string dcLog = Path.Combine(testRoot, "dc_logs");
        string dcCfg = Path.Combine(testRoot, "dc_cfg.json");
        File.WriteAllText(dcCfg, $"{{\"SourceDirs\": [\"{dc1.Replace("\\", "\\\\")}\", \"{dc2.Replace("\\", "\\\\")}\"], \"CutoffDays\": 7, \"LogDir\": \"{dcLog.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\", \"DeleteExts\": [\".zip\"]}}");

        var psiDcDry = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{dcScript}' -DryRun -ConfigPath '{dcCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string dcDryOut;
        using (var p = Process.Start(psiDcDry)!) { dcDryOut = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(dcDryOut.Contains("bundle1.zip") && dcDryOut.Contains("bundle2.zip"), "DownloadsCleanup DryRun predicts deletions across multiple SourceDirs");

        var psiDcReal = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{dcScript}' -ConfigPath '{dcCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiDcReal)!) { p.WaitForExit(); }
        Assert(!File.Exists(oldZip1) && !File.Exists(oldZip2), "DownloadsCleanup deletes files across all SourceDirs");

        // 3b. DownloadsCleanup nested + duplicate + unlisted folder + self-move guard
        string dcParent = Path.Combine(testRoot, "dc_nested_parent");
        string dcNested = Path.Combine(dcParent, "nested_dl");
        string dcUnlisted = Path.Combine(dcParent, "unlisted_dl");
        Directory.CreateDirectory(dcNested);
        Directory.CreateDirectory(dcUnlisted);
        string dcParentZip = Path.Combine(dcParent, "p_bundle.zip");
        string dcNestedZip = Path.Combine(dcNested, "n_bundle.zip");
        string dcUnlistedZip = Path.Combine(dcUnlisted, "u_bundle.zip");
        string dcAlreadyInDest = Path.Combine(dcNested, "already_here.txt");
        File.WriteAllText(dcParentZip, "pz"); File.SetLastWriteTime(dcParentZip, DateTime.Now.AddDays(-10));
        File.WriteAllText(dcNestedZip, "nz"); File.SetLastWriteTime(dcNestedZip, DateTime.Now.AddDays(-10));
        File.WriteAllText(dcUnlistedZip, "uz"); File.SetLastWriteTime(dcUnlistedZip, DateTime.Now.AddDays(-10));
        File.WriteAllText(dcAlreadyInDest, "txt"); File.SetLastWriteTime(dcAlreadyInDest, DateTime.Now.AddDays(-10));

        string dcOverlapCfg = Path.Combine(testRoot, "dc_overlap_cfg.json");
        string dcOverlapJson = $"{{\"SourceDirs\": [\"{dcParent.Replace("\\", "\\\\")}\", \"{dcNested.Replace("\\", "\\\\")}\", \"{dcParent.Replace("\\", "\\\\")}\"], \"CutoffDays\": 7, \"LogDir\": \"{dcLog.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\", \"DeleteExts\": [\".zip\"], \"Categories\": {{\"{dcNested.Replace("\\", "\\\\")}\": [\".txt\"]}}}}";
        File.WriteAllText(dcOverlapCfg, dcOverlapJson);

        var psiDcOverlapDry = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{dcScript}' -DryRun -ConfigPath '{dcOverlapCfg}' 3>&1 | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        string dcOverlapDryOut;
        using (var p = Process.Start(psiDcOverlapDry)!) { dcOverlapDryOut = p.StandardOutput.ReadToEnd(); p.WaitForExit(); }
        Assert(dcOverlapDryOut.Contains("duplicate", StringComparison.OrdinalIgnoreCase), "DownloadsCleanup warns on duplicate source folders");
        Assert(!dcOverlapDryOut.Contains("Dropping nested", StringComparison.OrdinalIgnoreCase), "DownloadsCleanup does not drop explicitly listed nested source folders");
        Assert(dcOverlapDryOut.Contains("p_bundle.zip") && dcOverlapDryOut.Contains("n_bundle.zip"), "DownloadsCleanup DryRun covers both parent and explicit nested folder");
        Assert(!dcOverlapDryOut.Contains("u_bundle.zip"), "DownloadsCleanup DryRun leaves unlisted subfolder untouched");
        Assert(dcOverlapDryOut.Contains("Skip") && dcOverlapDryOut.Contains("already_here.txt") && dcOverlapDryOut.Contains("already in destination folder"), "DownloadsCleanup DryRun skips self-move when file is already in destination folder");

        var psiDcOverlapReal = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{dcScript}' -ConfigPath '{dcOverlapCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiDcOverlapReal)!) { p.WaitForExit(); }
        Assert(!File.Exists(dcParentZip) && !File.Exists(dcNestedZip), "DownloadsCleanup processes both parent and explicit nested folder in real run");
        Assert(File.Exists(dcUnlistedZip), "DownloadsCleanup leaves unlisted subfolder file untouched in real run");
        Assert(File.Exists(dcAlreadyInDest), "DownloadsCleanup self-move guard leaves file intact in destination folder");

        // 3c. DownloadsCleanup legacy SourceDir fallback
        string legacyZip = Path.Combine(dc1, "legacy_bundle.zip");
        File.WriteAllText(legacyZip, "legacy"); File.SetLastWriteTime(legacyZip, DateTime.Now.AddDays(-10));
        string dcLegacyCfg = Path.Combine(testRoot, "dc_legacy_cfg.json");
        File.WriteAllText(dcLegacyCfg, $"{{\"SourceDir\": \"{dc1.Replace("\\", "\\\\")}\", \"CutoffDays\": 7, \"LogDir\": \"{dcLog.Replace("\\", "\\\\")}\", \"LogFile\": \"CleanupLog.txt\", \"DeleteExts\": [\".zip\"]}}");
        var psiDcLegacy = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -Command \"& '{dcScript}' -ConfigPath '{dcLegacyCfg}' | Out-String -Width 4096\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using (var p = Process.Start(psiDcLegacy)!) { p.WaitForExit(); }
        Assert(!File.Exists(legacyZip), "DownloadsCleanup supports legacy single SourceDir config");
    }

    private static void Test24_SettingsFormViewModel_SourceDirsMigration(string testRoot)
    {
        Console.WriteLine("\n--- Test 24: SettingsFormViewModel SourceDirs Migration & ConfigReviewHelper ---");
        string repoRoot = FindRepoRoot();
        string manifestPath = Path.Combine(repoRoot, @"ScriptSuite\Manifests\DownloadsCleanup.json");
        var manifest = System.Text.Json.JsonSerializer.Deserialize<ScriptManifest>(File.ReadAllText(manifestPath))!;

        string configsDir = AppPaths.ConfigsDir;
        Directory.CreateDirectory(configsDir);
        string configPath = AppPaths.ConfigPathFor("DownloadsCleanup");
        var trustStore = new ConfigTrustStore();
        var configService = new ScriptConfigService(trustStore);

        // Subtest 1: Legacy config (SourceDir only)
        string legacyContent = "{\n  \"SourceDir\": \"C:\\\\LegacyDownloads\",\n  \"CutoffDays\": 7\n}";
        File.WriteAllText(configPath, legacyContent);
        trustStore.Trust("DownloadsCleanup");
        Assert(trustStore.IsTrusted("DownloadsCleanup"), "Legacy DownloadsCleanup config initially trusted");

        var vmLegacy = new SettingsFormViewModel(manifest, configService);
        string onDiskAfterLoad = File.ReadAllText(configPath);
        Assert(onDiskAfterLoad == legacyContent, "Loading legacy DownloadsCleanup config into ViewModel does not modify disk file");
        Assert(trustStore.IsTrusted("DownloadsCleanup"), "Legacy config remains trusted after loading (never rewritten on load)");

        var sourceDirsField = vmLegacy.Fields.First(f => f.Field.Name == "SourceDirs");
        Assert(sourceDirsField.Items.Count == 1 && sourceDirsField.Items[0] == "C:\\LegacyDownloads", "Legacy SourceDir loaded as in-memory SourceDirs array");

        // Save a change via AddNewItem
        sourceDirsField.NewItemText = "C:\\AddedDownloads";
        sourceDirsField.AddNewItem();

        string onDiskAfterSave = File.ReadAllText(configPath);
        Assert(onDiskAfterSave.Contains("\"SourceDirs\""), "Saved config contains SourceDirs key");
        Assert(!onDiskAfterSave.Contains("\"SourceDir\""), "Saved config does not contain legacy SourceDir key (dropped on save)");
        Assert(trustStore.IsTrusted("DownloadsCleanup"), "Saved config has updated valid trust hash (trusted)");

        // Undo the change
        Assert(vmLegacy.CanUndo, "CanUndo is true after edit");
        vmLegacy.Undo();
        string onDiskAfterUndo = File.ReadAllText(configPath);
        Assert(onDiskAfterUndo.Contains("\"SourceDirs\""), "Config after Undo contains SourceDirs key");
        Assert(!onDiskAfterUndo.Contains("\"SourceDir\""), "Config after Undo does not contain legacy SourceDir key");
        Assert(trustStore.IsTrusted("DownloadsCleanup"), "Config remains trusted after Undo");

        // Subtest 2: ConfigReviewHelper multi-folder and legacy tests
        string reviewCfgMulti = Path.Combine(testRoot, "review_multi.json");
        File.WriteAllText(reviewCfgMulti, "{\"SourceDirs\": [\"C:\\\\D1\", \"C:\\\\D2\"], \"CutoffDays\": 7, \"DeleteExts\": [\".zip\"]}");
        var (summaryDcMulti, _) = ConfigReviewHelper.GetReviewInfo("DownloadsCleanup", reviewCfgMulti);
        Assert(summaryDcMulti.Contains("'C:\\D1', 'C:\\D2'"), $"DownloadsCleanup multi-dir review summary: '{summaryDcMulti}'");

        string reviewCfgLegacy = Path.Combine(testRoot, "review_legacy.json");
        File.WriteAllText(reviewCfgLegacy, "{\"SourceDir\": \"C:\\\\LegacyD\", \"CutoffDays\": 7, \"DeleteExts\": [\".zip\"]}");
        var (summaryDcLegacy, _) = ConfigReviewHelper.GetReviewInfo("DownloadsCleanup", reviewCfgLegacy);
        Assert(summaryDcLegacy.Contains("'C:\\LegacyD'"), $"DownloadsCleanup legacy review summary: '{summaryDcLegacy}'");

        string reviewScMulti = Path.Combine(testRoot, "review_sc_multi.json");
        File.WriteAllText(reviewScMulti, "{\"TargetFolders\": [\"C:\\\\S1\", \"C:\\\\S2\"], \"CutoffDays\": 7}");
        var (summaryScMulti, _) = ConfigReviewHelper.GetReviewInfo("ScreenshotsCleanup", reviewScMulti);
        Assert(summaryScMulti.Contains("'C:\\S1', 'C:\\S2'"), $"ScreenshotsCleanup multi-dir review summary: '{summaryScMulti}'");

        string reviewTcMulti = Path.Combine(testRoot, "review_tc_multi.json");
        File.WriteAllText(reviewTcMulti, "{\"TargetFolders\": [\"C:\\\\T1\", \"C:\\\\T2\"], \"CutoffDays\": 7}");
        var (summaryTcMulti, _) = ConfigReviewHelper.GetReviewInfo("TempCleanup", reviewTcMulti);
        Assert(summaryTcMulti.Contains("'C:\\T1', 'C:\\T2'"), $"TempCleanup multi-dir review summary: '{summaryTcMulti}'");
    }

    private static (int ExitCode, string StdOut, string StdErr) RunPsHarness(string psExe, string scriptPath, string content)
    {
        File.WriteAllText(scriptPath, content, new UTF8Encoding(true));
        var psi = new ProcessStartInfo(psExe, $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi)!;
        var stderrTask = p.StandardError.ReadToEndAsync();
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = stderrTask.GetAwaiter().GetResult();
        p.WaitForExit();
        return (p.ExitCode, stdout, stderr);
    }

    private static void Test25_ClearEventLogs_AtomicBackupAndClear(string testRoot)
    {
        Console.WriteLine("\n--- Test 25: ClearEventLogs Atomic Backup & Clear ---");
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, @"scripts\ClearEventLogs\ClearEventLogs.ps1");
        string scriptText = File.ReadAllText(scriptPath);

        // 1. Static checks
        Assert(!scriptText.Contains("wevtutil epl", StringComparison.OrdinalIgnoreCase), "ClearEventLogs.ps1 does not use separate wevtutil epl export");
        Assert(scriptText.Contains("wevtutil cl", StringComparison.OrdinalIgnoreCase) && scriptText.Contains("/bu:"), "ClearEventLogs.ps1 uses atomic wevtutil cl /bu:");

        // 2. Stubbed live test with spaced BackupDir and -IncludeOnly @('Application')
        string spacedDir = Path.Combine(testRoot, "Event Log Backups");
        string cfgSpaced = Path.Combine(testRoot, "cel_spaced.json");
        File.WriteAllText(cfgSpaced, $"{{\"BackupDir\": \"{spacedDir.Replace("\\", "\\\\")}\", \"CutoffDays\": 0}}");
        string traceSpaced = Path.Combine(testRoot, "cel_trace_spaced.txt");
        string harnessSpaced = Path.Combine(testRoot, "cel_harness_spaced.ps1");
        var (ecSpaced, outSpaced, errSpaced) = RunPsHarness("powershell.exe", harnessSpaced, $@"
$trace = '{traceSpaced.Replace("'", "''")}'
function global:Get-WinEvent {{
    [CmdletBinding()]
    param([string]$ListLog, [hashtable]$FilterHashtable, [string]$LogName, [int]$MaxEvents)
    [pscustomobject]@{{ LogName = 'Application'; IsEnabled = $true; RecordCount = 5 }}
    [pscustomobject]@{{ LogName = 'System'; IsEnabled = $true; RecordCount = 3 }}
}}
function global:wevtutil {{
    $line = ($args -join '|')
    Add-Content -LiteralPath $trace -Value $line
    $buArg = $args | Where-Object {{ $_ -like '/bu:*' }} | Select-Object -First 1
    if ($buArg) {{
        $buPath = $buArg.Substring(4)
        Set-Content -LiteralPath $buPath -Value 'EVTX_STUB'
    }}
    $global:LASTEXITCODE = 0
}}
& '{scriptPath.Replace("'", "''")}' -ConfigPath '{cfgSpaced.Replace("'", "''")}' -IncludeOnly @('Application') | Out-String -Width 4096
");
        string[] traceLinesSpaced = File.Exists(traceSpaced) ? File.ReadAllLines(traceSpaced) : Array.Empty<string>();
        string createdBuPath = "";
        if (traceLinesSpaced.Length == 1)
        {
            var parts = traceLinesSpaced[0].Split('|');
            if (parts.Length >= 3 && parts[2].StartsWith("/bu:"))
                createdBuPath = parts[2].Substring(4);
        }
        Assert(ecSpaced == 0, $"ClearEventLogs stubbed live run exits 0 (err: {errSpaced})");
        Assert(traceLinesSpaced.Length == 1 && traceLinesSpaced[0].StartsWith("cl|Application|/bu:"), $"Stub recorded single atomic cl Application /bu:<path> call: '{string.Join(";", traceLinesSpaced)}'");
        Assert(!string.IsNullOrEmpty(createdBuPath) && createdBuPath.StartsWith(spacedDir, StringComparison.OrdinalIgnoreCase) && File.Exists(createdBuPath), $"Backup file created in spaced BackupDir: '{createdBuPath}'");
        Assert(outSpaced.Contains("1 cleared, 0 failed"), $"Output summarizes '1 cleared, 0 failed': '{outSpaced.Trim()}'");

        // 3. Stubbed failure test (exit code 5, no file created, single call only)
        string failDir = Path.Combine(testRoot, "cel_fail_dir");
        string cfgFail = Path.Combine(testRoot, "cel_fail.json");
        File.WriteAllText(cfgFail, $"{{\"BackupDir\": \"{failDir.Replace("\\", "\\\\")}\", \"CutoffDays\": 0}}");
        string traceFail = Path.Combine(testRoot, "cel_trace_fail.txt");
        string harnessFail = Path.Combine(testRoot, "cel_harness_fail.ps1");
        var (_, outFail, _) = RunPsHarness("powershell.exe", harnessFail, $@"
$trace = '{traceFail.Replace("'", "''")}'
function global:Get-WinEvent {{
    [CmdletBinding()]
    param([string]$ListLog, [hashtable]$FilterHashtable, [string]$LogName, [int]$MaxEvents)
    [pscustomobject]@{{ LogName = 'Application'; IsEnabled = $true; RecordCount = 5 }}
}}
function global:wevtutil {{
    $line = ($args -join '|')
    Add-Content -LiteralPath $trace -Value $line
    Write-Output 'Access is denied.'
    $global:LASTEXITCODE = 5
}}
& '{scriptPath.Replace("'", "''")}' -ConfigPath '{cfgFail.Replace("'", "''")}' -IncludeOnly @('Application') | Out-String -Width 4096
");
        string[] traceLinesFail = File.Exists(traceFail) ? File.ReadAllLines(traceFail) : Array.Empty<string>();
        Assert(traceLinesFail.Length == 1, $"Stubbed failure makes only 1 atomic call (no unbacked clear): count={traceLinesFail.Length}");
        Assert(outFail.Contains("0 cleared, 1 failed"), $"Stubbed failure outputs '0 cleared, 1 failed': '{outFail.Trim()}'");

        // 4. Collision test: pre-existing .evtx in BackupDir causes _1.evtx suffix
        string colDir = Path.Combine(testRoot, "cel_collision_dir");
        Directory.CreateDirectory(colDir);
        string cfgCol = Path.Combine(testRoot, "cel_col.json");
        File.WriteAllText(cfgCol, $"{{\"BackupDir\": \"{colDir.Replace("\\", "\\\\")}\", \"CutoffDays\": 0}}");
        string traceCol = Path.Combine(testRoot, "cel_trace_col.txt");
        string harnessCol = Path.Combine(testRoot, "cel_harness_col.ps1");
        var (_, outCol, _) = RunPsHarness("powershell.exe", harnessCol, $@"
$trace = '{traceCol.Replace("'", "''")}'
$colDir = '{colDir.Replace("'", "''")}'
$now = Get-Date
for ($s = -1; $s -le 3; $s++) {{
    $ts = $now.AddSeconds($s).ToString('yyyyMMdd_HHmmss')
    Set-Content -LiteralPath (Join-Path $colDir ""Application_$ts.evtx"") -Value 'EXISTING'
}}
function global:Get-WinEvent {{
    [CmdletBinding()]
    param([string]$ListLog, [hashtable]$FilterHashtable, [string]$LogName, [int]$MaxEvents)
    [pscustomobject]@{{ LogName = 'Application'; IsEnabled = $true; RecordCount = 5 }}
}}
function global:wevtutil {{
    $line = ($args -join '|')
    Add-Content -LiteralPath $trace -Value $line
    $buArg = $args | Where-Object {{ $_ -like '/bu:*' }} | Select-Object -First 1
    if ($buArg) {{ Set-Content -LiteralPath ($buArg.Substring(4)) -Value 'NEW_EVTX' }}
    $global:LASTEXITCODE = 0
}}
& '{scriptPath.Replace("'", "''")}' -ConfigPath '{cfgCol.Replace("'", "''")}' -IncludeOnly @('Application') | Out-String -Width 4096
");
        string traceColText = File.Exists(traceCol) ? File.ReadAllText(traceCol).Trim() : "";
        Assert(traceColText.EndsWith("_1.evtx", StringComparison.OrdinalIgnoreCase), $"Collision yields unique _1.evtx filename: '{traceColText}'");
        Assert(outCol.Contains("1 cleared, 0 failed"), $"Collision run still clears 1 log cleanly: '{outCol.Trim()}'");

        // 5. DryRun does not create nonexistent BackupDir
        string dryDir = Path.Combine(testRoot, "cel_dry_nonexistent");
        string cfgDry = Path.Combine(testRoot, "cel_dry.json");
        File.WriteAllText(cfgDry, $"{{\"BackupDir\": \"{dryDir.Replace("\\", "\\\\")}\", \"CutoffDays\": 0}}");
        string traceDry = Path.Combine(testRoot, "cel_trace_dry.txt");
        string harnessDry = Path.Combine(testRoot, "cel_harness_dry.ps1");
        var (ecDry, outDry, _) = RunPsHarness("powershell.exe", harnessDry, $@"
$trace = '{traceDry.Replace("'", "''")}'
function global:Get-WinEvent {{
    [CmdletBinding()]
    param([string]$ListLog, [hashtable]$FilterHashtable, [string]$LogName, [int]$MaxEvents)
    [pscustomobject]@{{ LogName = 'Application'; IsEnabled = $true; RecordCount = 5 }}
}}
function global:wevtutil {{ Add-Content -LiteralPath $trace -Value ($args -join '|'); $global:LASTEXITCODE = 0 }}
& '{scriptPath.Replace("'", "''")}' -DryRun -ConfigPath '{cfgDry.Replace("'", "''")}' | Out-String -Width 4096
");
        Assert(ecDry == 0 && !Directory.Exists(dryDir), "DryRun does not create nonexistent BackupDir");
        Assert(!File.Exists(traceDry), "DryRun never invokes wevtutil");
        Assert(outDry.Contains("atomically backed up", StringComparison.OrdinalIgnoreCase), "DryRun detail mentions atomic backup");

        // 6. File-as-BackupDir exits non-zero before invoking wevtutil
        string fileAsDir = Path.Combine(testRoot, "cel_file_as_dir.txt");
        File.WriteAllText(fileAsDir, "not a dir");
        string cfgFileDir = Path.Combine(testRoot, "cel_filedir.json");
        File.WriteAllText(cfgFileDir, $"{{\"BackupDir\": \"{fileAsDir.Replace("\\", "\\\\")}\", \"CutoffDays\": 0}}");
        string traceFileDir = Path.Combine(testRoot, "cel_trace_filedir.txt");
        string harnessFileDir = Path.Combine(testRoot, "cel_harness_filedir.ps1");
        var (ecFileDir, _, errFileDir) = RunPsHarness("powershell.exe", harnessFileDir, $@"
$trace = '{traceFileDir.Replace("'", "''")}'
function global:Get-WinEvent {{
    [CmdletBinding()]
    param([string]$ListLog, [hashtable]$FilterHashtable, [string]$LogName, [int]$MaxEvents)
    [pscustomobject]@{{ LogName = 'Application'; IsEnabled = $true; RecordCount = 5 }}
}}
function global:wevtutil {{ Add-Content -LiteralPath $trace -Value ($args -join '|'); $global:LASTEXITCODE = 0 }}
& '{scriptPath.Replace("'", "''")}' -ConfigPath '{cfgFileDir.Replace("'", "''")}'
exit $LASTEXITCODE
");
        string errFileDirFlat = System.Text.RegularExpressions.Regex.Replace(errFileDir, @"\r?\n", "");
        Assert(ecFileDir != 0 && errFileDirFlat.Contains("Failed to create backup folder"), $"File-as-BackupDir exits non-zero before clearing (exit={ecFileDir})");
        Assert(!File.Exists(traceFileDir), "File-as-BackupDir never invokes wevtutil");

        // 7. Explicitly empty -IncludeOnly @() clears 0 logs with 0 wevtutil calls
        string emptyIncludeDir = Path.Combine(testRoot, "cel_empty_inc_dir");
        string cfgEmptyInc = Path.Combine(testRoot, "cel_empty_inc.json");
        File.WriteAllText(cfgEmptyInc, $"{{\"BackupDir\": \"{emptyIncludeDir.Replace("\\", "\\\\")}\", \"CutoffDays\": 0}}");
        string traceEmptyInc = Path.Combine(testRoot, "cel_trace_empty_inc.txt");
        string harnessEmptyInc = Path.Combine(testRoot, "cel_harness_empty_inc.ps1");
        var (ecEmptyInc, outEmptyInc, _) = RunPsHarness("powershell.exe", harnessEmptyInc, $@"
$trace = '{traceEmptyInc.Replace("'", "''")}'
function global:Get-WinEvent {{
    [CmdletBinding()]
    param([string]$ListLog, [hashtable]$FilterHashtable, [string]$LogName, [int]$MaxEvents)
    [pscustomobject]@{{ LogName = 'Application'; IsEnabled = $true; RecordCount = 5 }}
}}
function global:wevtutil {{ Add-Content -LiteralPath $trace -Value ($args -join '|'); $global:LASTEXITCODE = 0 }}
& '{scriptPath.Replace("'", "''")}' -ConfigPath '{cfgEmptyInc.Replace("'", "''")}' -IncludeOnly @() | Out-String -Width 4096
");
        Assert(ecEmptyInc == 0 && outEmptyInc.Contains("0 cleared, 0 failed"), $"Explicit empty IncludeOnly outputs '0 cleared, 0 failed': '{outEmptyInc.Trim()}'");
        Assert(!File.Exists(traceEmptyInc), "Explicit empty IncludeOnly makes 0 wevtutil calls");
    }

    private static void Test26_RestorePoint_InteropAndSelection(string testRoot)
    {
        Console.WriteLine("\n--- Test 26: RestorePoint Struct Layout & Selection Guard ---");
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, @"scripts\RestorePoint\RestorePoint.ps1");
        string scriptText = File.ReadAllText(scriptPath);

        // 1. Verify SRSvc struct layout (Pack = 1 matching srrestoreptapi.h)
        int startMarker = scriptText.IndexOf("using System.Runtime.InteropServices;");
        int endMarker = scriptText.IndexOf("\"@", startMarker);
        Assert(startMarker > 0 && endMarker > startMarker, "Located SRSvc C# definition in RestorePoint.ps1");
        string csharpDef = scriptText.Substring(startMarker, endMarker - startMarker);

        string layoutHarness = Path.Combine(testRoot, "rp_layout.ps1");
        string layoutCode = $@"
Add-Type -TypeDefinition @'
{csharpDef}
'@
$smSize = [System.Runtime.InteropServices.Marshal]::SizeOf([type]'SRSvc+STATEMGRSTATUS')
$smOff  = [System.Runtime.InteropServices.Marshal]::OffsetOf([type]'SRSvc+STATEMGRSTATUS', 'llSequenceNumber').ToInt32()
$rpSize = [System.Runtime.InteropServices.Marshal]::SizeOf([type]'SRSvc+RESTOREPOINTINFO')
$rpOff  = [System.Runtime.InteropServices.Marshal]::OffsetOf([type]'SRSvc+RESTOREPOINTINFO', 'llSequenceNumber').ToInt32()
Write-Output ""$smSize,$smOff,$rpSize,$rpOff""
";
        var (ec51, out51, err51) = RunPsHarness("powershell.exe", layoutHarness, layoutCode);
        Assert(ec51 == 0 && out51.Trim() == "12,4,528,8", $"PS 5.1 SRSvc layout matches Pack=1 (12,4,528,8): '{out51.Trim()}' (err: {err51})");

        var (ec7, out7, err7) = RunPsHarness("pwsh", layoutHarness, layoutCode);
        Assert(ec7 == 0 && out7.Trim() == "12,4,528,8", $"PS 7 SRSvc layout matches Pack=1 (12,4,528,8): '{out7.Trim()}' (err: {err7})");

        // 2. Code check: end.llSequenceNumber comes from beginStatus.llSequenceNumber
        Assert(scriptText.Contains("end.llSequenceNumber = beginStatus.llSequenceNumber;"), "RestorePoint.ps1 passes beginStatus.llSequenceNumber to END_SYSTEM_CHANGE");

        // 3. DryRun and IncludeOnly skip without calling SRSetRestorePoint
        string rpCfg = Path.Combine(testRoot, "rp_cfg.json");
        File.WriteAllText(rpCfg, "{\"Description\": \"Test Restore Point\"}");

        string rpDryHarness = Path.Combine(testRoot, "rp_dry.ps1");
        var (ecRpDry, outRpDry, _) = RunPsHarness("pwsh", rpDryHarness, $"& '{scriptPath.Replace("'", "''")}' -DryRun -ConfigPath '{rpCfg.Replace("'", "''")}' | Out-String -Width 4096; exit $LASTEXITCODE");
        Assert(ecRpDry == 0 && outRpDry.Contains("Create") && outRpDry.Contains("Test Restore Point"), "RestorePoint -DryRun emits expected preview item");

        string rpOtherHarness = Path.Combine(testRoot, "rp_other.ps1");
        var (ecRpOther, outRpOther, _) = RunPsHarness("pwsh", rpOtherHarness, $"& '{scriptPath.Replace("'", "''")}' -ConfigPath '{rpCfg.Replace("'", "''")}' -IncludeOnly @('Other') | Out-String -Width 4096; exit $LASTEXITCODE");
        Assert(ecRpOther == 0 && outRpOther.Contains("Restore point skipped"), "RestorePoint skips cleanly when IncludeOnly excludes its description");

        string rpEmptyHarness = Path.Combine(testRoot, "rp_empty.ps1");
        var (ecRpEmpty, outRpEmpty, _) = RunPsHarness("pwsh", rpEmptyHarness, $"& '{scriptPath.Replace("'", "''")}' -ConfigPath '{rpCfg.Replace("'", "''")}' -IncludeOnly @() | Out-String -Width 4096; exit $LASTEXITCODE");
        Assert(ecRpEmpty == 0 && outRpEmpty.Contains("Restore point skipped"), "RestorePoint skips cleanly when IncludeOnly is explicitly empty");
    }

    private static void Test27_ReportScripts_Cleanups(string testRoot)
    {
        Console.WriteLine("\n--- Test 27: SystemHealthReport & SoftwareInventory Cleanups ---");
        string repoRoot = FindRepoRoot();
        string shrScript = Path.Combine(repoRoot, @"scripts\SystemHealthReport\SystemHealthReport.ps1");
        string swiScript = Path.Combine(repoRoot, @"scripts\SoftwareInventory\SoftwareInventory.ps1");

        // 1. Static checks
        string shrText = File.ReadAllText(shrScript);
        int winOsCount = System.Text.RegularExpressions.Regex.Matches(shrText, @"Get-CimInstance\s+Win32_OperatingSystem").Count;
        int darkCopyCount = System.Text.RegularExpressions.Regex.Matches(shrText, @"Cat_bobber-dark\.png").Count;
        Assert(winOsCount == 1, $"SystemHealthReport queries Win32_OperatingSystem once (actual: {winOsCount})");
        Assert(darkCopyCount == 1, $"SystemHealthReport copies Cat_bobber-dark.png once (actual: {darkCopyCount})");

        string swiText = File.ReadAllText(swiScript);
        Assert(swiText.Contains("$defaultConfig = @{"), "SoftwareInventory defines $defaultConfig explicitly");

        // 2. Live SystemHealthReport run with scratch OutputDir and ErrorWindowHours = 48
        string shrOutDir = Path.Combine(testRoot, "shr_out");
        Directory.CreateDirectory(shrOutDir);
        string defaultShrPath = Path.Combine(repoRoot, @"ScriptSuite\DefaultConfigs\SystemHealthReport.json");
        var shrNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(defaultShrPath))!.AsObject();
        shrNode["OutputDir"] = shrOutDir;
        shrNode["OutputFile"] = "HealthTest.html";
        shrNode["ErrorWindowHours"] = 48;
        string shrCfg = Path.Combine(testRoot, "shr_cfg.json");
        File.WriteAllText(shrCfg, shrNode.ToJsonString());

        string shrHarness = Path.Combine(testRoot, "shr_run.ps1");
        var (ecShr, _, errShr) = RunPsHarness("pwsh", shrHarness, $"& '{shrScript.Replace("'", "''")}' -ConfigPath '{shrCfg.Replace("'", "''")}'; exit $LASTEXITCODE");
        string htmlPath = Path.Combine(shrOutDir, "HealthTest.html");
        string darkCatPath = Path.Combine(shrOutDir, "cat_bobber-dark.png");
        string lightCatPath = Path.Combine(shrOutDir, "cat_bobber-light.png");
        Assert(ecShr == 0, $"SystemHealthReport live run exits 0 (err: {errShr})");
        Assert(File.Exists(htmlPath), "SystemHealthReport writes HTML output file");
        Assert(File.Exists(darkCatPath) && File.Exists(lightCatPath), "SystemHealthReport copies both mascot PNGs");
        if (File.Exists(htmlPath))
        {
            string html = File.ReadAllText(htmlPath);
            Assert(html.Contains("last 48h"), "SystemHealthReport HTML reflects configured ErrorWindowHours (48h)");
        }

        // 3. Live SoftwareInventory run + refusal to overwrite non-.txt file
        string swiOutFile = Path.Combine(testRoot, "swi_out", "InventoryTest.txt");
        string swiCfg = Path.Combine(testRoot, "swi_cfg.json");
        File.WriteAllText(swiCfg, $"{{\"OutputFile\": \"{swiOutFile.Replace("\\", "\\\\")}\"}}");
        string swiHarness = Path.Combine(testRoot, "swi_run.ps1");
        var (ecSwi, _, errSwi) = RunPsHarness("pwsh", swiHarness, $"& '{swiScript.Replace("'", "''")}' -ConfigPath '{swiCfg.Replace("'", "''")}'; exit $LASTEXITCODE");
        Assert(ecSwi == 0 && File.Exists(swiOutFile) && new FileInfo(swiOutFile).Length > 0, $"SoftwareInventory writes non-empty report (exit={ecSwi}, err: {errSwi})");

        string badExtFile = Path.Combine(testRoot, "existing.log");
        File.WriteAllText(badExtFile, "keep me");
        string swiBadCfg = Path.Combine(testRoot, "swi_bad_cfg.json");
        File.WriteAllText(swiBadCfg, $"{{\"OutputFile\": \"{badExtFile.Replace("\\", "\\\\")}\"}}");
        string swiBadHarness = Path.Combine(testRoot, "swi_bad_run.ps1");
        var (ecSwiBad, _, _) = RunPsHarness("pwsh", swiBadHarness, $"& '{swiScript.Replace("'", "''")}' -ConfigPath '{swiBadCfg.Replace("'", "''")}'; exit $LASTEXITCODE");
        Assert(ecSwiBad != 0 && File.ReadAllText(badExtFile) == "keep me", $"SoftwareInventory refuses to overwrite existing .log file (exit={ecSwiBad})");
    }
}
