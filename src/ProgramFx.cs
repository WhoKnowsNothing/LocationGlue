/*
 * LocationGlue.exe — Keep Windows 11 "Location In Use" icon always visible.
 * .NET Framework 4.8 version — uses system runtime (~5-10MB, shared across all .NET apps).
 *
 * Uses System.Device.Location.GeoCoordinateWatcher (no WinRT needed).
 *
 * v1.2.1 — Single-instance guard, retry backoff, shared state, no Explorer restart.
 */

using System;
using System.Device.Location;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

class LocationGlue
{
    const string Version            = "1.2.1";
    const string TaskName           = "LocationGlue";
    const string InstanceMutexName  = "LocationGlue_Run_Instance";
    const string StateMapName       = "LocationGlue_State_v1";
    const int MinRetryDelayMs       = 3000;
    const int MaxRetryDelayMs       = 60000;

    [DllImport("kernel32.dll")]
    static extern bool AttachConsole(int dwProcessId);
    [DllImport("kernel32.dll")]
    static extern bool AllocConsole();

    const int ATTACH_PARENT_PROCESS = -1;
    const string TaskXmlFmt = @"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <Triggers>
    <LogonTrigger/>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{0}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Hidden>true</Hidden>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>""{1}""</Command>
      <Arguments>run</Arguments>
    </Exec>
  </Actions>
</Task>";

    static void Main(string[] args)
    {
        string cmd = args.Length > 0 ? args[0].ToLower() : "run";

        if (cmd == "run")
        {
            // Attach to an existing console if launched from a terminal; never allocate
            // a window here so Task Scheduler logon starts stay completely silent.
            bool hasConsole = AttachConsole(ATTACH_PARENT_PROCESS);
            RunForeground(hasConsole);
            return;
        }

        // For non-run commands, attach to parent console so output is visible.
        if (!AttachConsole(ATTACH_PARENT_PROCESS))
            AllocConsole();

        switch (cmd)
        {
            case "run":       RunForeground(false); break;
            case "install":   Install(); break;
            case "uninstall": Uninstall(); break;
            case "status":    Status(); break;
            case "setup":     SetupInteractive(); break;
            default:          PrintUsage(); break;
        }
    }

    static void RunForeground(bool hasConsole)
    {
        bool createdNew;
        using (var instanceMutex = new Mutex(true, InstanceMutexName, out createdNew))
        {
            if (!createdNew)
            {
                if (hasConsole) Console.WriteLine("[INFO] LocationGlue is already running.");
                return;
            }

            try
            {
                RunWatcher(hasConsole);
            }
            finally
            {
                try { instanceMutex.ReleaseMutex(); } catch { }
            }
        }
    }

    static void RunWatcher(bool hasConsole)
    {
        bool running = true;

        // Ctrl+C handler — only fires when attached to an interactive console
        if (hasConsole)
        {
            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                running = false;
                Console.WriteLine("\n[LG] Shutting down...");
            };
        }

        MemoryMappedFile stateMap = null;
        try { stateMap = MemoryMappedFile.CreateOrOpen(StateMapName, 16); } catch { }

        try
        {
            // Named event so the uninstaller can signal a graceful shutdown
            using (var shutdownEvent = new EventWaitHandle(false, EventResetMode.ManualReset, @"LocationGlue_Shutdown"))
            using (var watcher = new GeoCoordinateWatcher(GeoPositionAccuracy.Default))
            {
                watcher.MovementThreshold = 10000; // 10km — almost never fires
                watcher.StatusChanged += (s, e) => PublishState(stateMap, e.Status);
                watcher.PositionChanged += (s, e) =>
                {
                    // Discard — just keep the session alive
                };

                watcher.Start();
                PublishState(stateMap, watcher.Status);

                int retryDelayMs = MinRetryDelayMs;

                // Keep alive until shutdown signal or Ctrl+C
                while (running)
                {
                    int signaled = WaitHandle.WaitAny(new WaitHandle[] { shutdownEvent }, 1000);
                    if (signaled == 0) break;

                    // Periodically check if watcher is still healthy
                    if (watcher.Status == GeoPositionStatus.Disabled || watcher.Status == GeoPositionStatus.NoData)
                    {
                        watcher.Stop();
                        PublishState(stateMap, watcher.Status);
                        if (shutdownEvent.WaitOne(retryDelayMs)) break;
                        watcher.Start();
                        PublishState(stateMap, watcher.Status);
                        retryDelayMs = Math.Min(retryDelayMs * 2, MaxRetryDelayMs);
                    }
                    else
                    {
                        retryDelayMs = MinRetryDelayMs;
                    }
                }

                watcher.Stop();
            }
        }
        finally
        {
            if (stateMap != null) stateMap.Dispose();
        }
    }

    static byte StateToCode(GeoPositionStatus status)
    {
        switch (status)
        {
            case GeoPositionStatus.Ready:         return 1;
            case GeoPositionStatus.Disabled:      return 2;
            case GeoPositionStatus.NoData:        return 3;
            case GeoPositionStatus.Initializing:  return 4;
            default:                              return 0;
        }
    }

    static void PublishState(MemoryMappedFile map, GeoPositionStatus status)
    {
        if (map == null) return;
        try
        {
            using (var accessor = map.CreateViewAccessor(0, 1))
                accessor.Write(0, StateToCode(status));
        }
        catch { }
    }

    static bool TryReadState(out byte code)
    {
        code = 0;
        try
        {
            using (var map = MemoryMappedFile.OpenExisting(StateMapName))
            using (var accessor = map.CreateViewAccessor(0, 1))
            {
                code = accessor.ReadByte(0);
                return true;
            }
        }
        catch { return false; }
    }

    static string DescribeState(byte code)
    {
        switch (code)
        {
            case 1: return "Active (Ready)";
            case 2: return "Unavailable — Location Services disabled";
            case 3: return "NoData — waiting for location";
            case 4: return "Initializing";
            default: return "Unknown";
        }
    }

    static string GetExePath()
    {
        return Process.GetCurrentProcess().MainModule.FileName;
    }

    static bool IsElevated()
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    static int CountOtherInstances(int selfPid)
    {
        int n = 0;
        foreach (var p in Process.GetProcessesByName("LocationGlue"))
        {
            try
            {
                if (p.Id != selfPid) n++;
            }
            finally
            {
                p.Dispose();
            }
        }
        return n;
    }

    static void StopRunningInstances(int selfPid)
    {
        // Step 1: Graceful shutdown via named event
        if (CountOtherInstances(selfPid) > 0)
        {
            try
            {
                EventWaitHandle shutdownEvent;
                if (EventWaitHandle.TryOpenExisting(@"LocationGlue_Shutdown", out shutdownEvent))
                {
                    shutdownEvent.Set();
                    shutdownEvent.Dispose();

                    // Wait up to 5 seconds for graceful exit
                    for (int i = 0; i < 50; i++)
                    {
                        Thread.Sleep(100);
                        if (CountOtherInstances(selfPid) == 0) break;
                    }
                }
            }
            catch { /* best effort */ }
        }

        // Step 2: Hard kill any stragglers
        foreach (var p in Process.GetProcessesByName("LocationGlue"))
        {
            try
            {
                if (p.Id != selfPid)
                {
                    p.Kill();
                    p.WaitForExit(3000);
                }
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }
    }

    static void Install()
    {
        // If not admin, re-launch ourselves elevated
        if (!IsElevated())
        {
            Console.WriteLine("[INFO] Administrator privileges required. Elevating...");
            var selfPsi = new ProcessStartInfo
            {
                FileName = GetExePath(),
                Arguments = "install",
                UseShellExecute = true,
                Verb = "runas",  // Triggers UAC prompt
            };
            try
            {
                var selfP = Process.Start(selfPsi);
                selfP.WaitForExit();
                Environment.Exit(selfP.ExitCode);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // User declined UAC prompt
                Console.Error.WriteLine("[ERR] Administrator privileges required to create scheduled task.");
                Environment.Exit(1);
            }
        }

        string exePath = GetExePath();
        string xmlFile = System.IO.Path.GetTempFileName();
        string userId  = Environment.UserDomainName + "\\" + Environment.UserName;

        // Clean up legacy Startup shortcut from v1.1.x
        string legacyShortcut = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            "LocationGlue.lnk");
        try
        {
            if (System.IO.File.Exists(legacyShortcut))
            {
                System.IO.File.Delete(legacyShortcut);
                Console.WriteLine("[OK]  Removed legacy Startup shortcut.");
            }
        }
        catch { /* best effort */ }

        try
        {
            // Write task XML (avoids schtasks argument-quoting issues with paths containing spaces)
            string xml = string.Format(TaskXmlFmt, userId, exePath);
            System.IO.File.WriteAllText(xmlFile, xml);

            var psi = new ProcessStartInfo
            {
                FileName  = "schtasks",
                Arguments = string.Format("/create /tn \"{0}\" /xml \"{1}\" /f", TaskName, xmlFile),
                UseShellExecute = false,
                CreateNoWindow  = true,
                WindowStyle     = ProcessWindowStyle.Hidden,
            };

            using (var p = Process.Start(psi))
            {
                p.WaitForExit(60000);
                if (p.ExitCode != 0)
                {
                    Console.Error.WriteLine("[ERR] schtasks exited with code {0}", p.ExitCode);
                    Environment.Exit(1);
                }
            }

            Console.WriteLine("[OK]  Scheduled task '{0}' created.", TaskName);
            Console.WriteLine("[OK]  LocationGlue will start automatically at every logon.");
        }
        finally
        {
            try { System.IO.File.Delete(xmlFile); } catch { }
        }
    }

    static void Uninstall()
    {
        // If not admin, re-launch ourselves elevated
        if (!IsElevated())
        {
            Console.WriteLine("[INFO] Administrator privileges required. Elevating...");
            var selfPsi = new ProcessStartInfo
            {
                FileName = GetExePath(),
                Arguments = "uninstall",
                UseShellExecute = true,
                Verb = "runas",
            };
            try
            {
                var selfP = Process.Start(selfPsi);
                selfP.WaitForExit();
                Environment.Exit(selfP.ExitCode);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine("[ERR] Administrator privileges required to remove scheduled task.");
                Environment.Exit(1);
            }
        }

        int selfPid = Process.GetCurrentProcess().Id;

        StopRunningInstances(selfPid);
        Console.WriteLine("[OK]  Stopped running instances");

        // Step 2: Remove scheduled task
        var psiTask = new ProcessStartInfo
        {
            FileName  = "schtasks",
            Arguments = string.Format("/delete /tn \"{0}\" /f", TaskName),
            UseShellExecute = false,
            CreateNoWindow  = true,
            WindowStyle     = ProcessWindowStyle.Hidden,
        };
        using (var p = Process.Start(psiTask))
        {
            p.WaitForExit(30000);
            if (p.ExitCode == 0)
                Console.WriteLine("[OK]  Scheduled task removed");
            else
                Console.WriteLine("[INFO] No scheduled task to remove (code {0})", p.ExitCode);
        }

        Console.WriteLine("[DONE] LocationGlue uninstalled.");
    }

    static void Status()
    {
        Console.WriteLine("========================================");
        Console.WriteLine("  LocationGlue v" + Version);
        Console.WriteLine("  Keep Windows 11 location icon steady");
        Console.WriteLine("========================================");
        Console.WriteLine();

        // ---- Scheduled task check ----
        var psiTask = new ProcessStartInfo
        {
            FileName  = "schtasks",
            Arguments = string.Format("/query /tn \"{0}\" /fo csv /nh", TaskName),
            UseShellExecute = false,
            CreateNoWindow  = true,
            WindowStyle     = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
        };

        bool taskExists = false;
        try
        {
            using (var p = Process.Start(psiTask))
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(15000);
                taskExists = p.ExitCode == 0 && output.Contains(TaskName);
            }
        }
        catch { /* keep default false */ }

        string statusText = taskExists ? "INSTALLED" : "NOT INSTALLED";
        Console.WriteLine("  Auto-start:  [{0}]  (Task Scheduler: {1})", statusText, TaskName);

        // ---- Check Startup shortcut (legacy) ----
        string shortcutPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            "LocationGlue.lnk");
        if (System.IO.File.Exists(shortcutPath))
        {
            Console.WriteLine("  [NOTE] Legacy Startup shortcut still exists.");
            Console.WriteLine("         Run 'install' again to migrate to Task Scheduler.");
        }

        Console.WriteLine();

        // ---- Running instances ----
        int selfPid = Process.GetCurrentProcess().Id;
        var running = Process.GetProcessesByName("LocationGlue");
        int otherCount = 0;
        foreach (var p in running)
        {
            try
            {
                if (p.Id == selfPid) continue;
                otherCount++;
                double memMB = p.PrivateMemorySize64 / 1024.0 / 1024.0;
                TimeSpan uptime = DateTime.Now - p.StartTime;
                string uptimeStr = uptime.TotalDays >= 1
                    ? string.Format("{0}d {1}h {2}m", (int)uptime.TotalDays, uptime.Hours, uptime.Minutes)
                    : string.Format("{0}h {1}m {2}s", uptime.Hours, uptime.Minutes, uptime.Seconds);
                Console.WriteLine("  Running instance #{0}:", otherCount);
                Console.WriteLine("    PID:       {0}", p.Id);
                Console.WriteLine("    Started:   {0:yyyy-MM-dd HH:mm:ss}", p.StartTime);
                Console.WriteLine("    Uptime:    {0}", uptimeStr);
                Console.WriteLine("    Memory:    {0:0.0} MB (private)", memMB);
            }
            finally
            {
                p.Dispose();
            }
        }

        if (otherCount == 0)
        {
            Console.WriteLine("  Status:      NOT RUNNING");
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine("  Total running: {0} instance(s)", otherCount);

            byte stateCode;
            if (TryReadState(out stateCode))
            {
                Console.WriteLine("  Location:    {0}", DescribeState(stateCode));
                if (stateCode == 2)
                {
                    Console.WriteLine("               Enable Settings > Privacy & security > Location");
                    Console.WriteLine("               and 'Let desktop apps access your location'.");
                }
            }
            else
            {
                Console.WriteLine("  Location:    Unknown (state not published)");
            }
        }

        Console.WriteLine();
        Console.WriteLine("  Exe:        {0}", Process.GetCurrentProcess().MainModule.FileName);
        Console.WriteLine("========================================");
    }

    static bool IsTaskInstalled()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName  = "schtasks",
                Arguments = string.Format("/query /tn \"{0}\" /fo csv /nh", TaskName),
                UseShellExecute = false,
                CreateNoWindow  = true,
                WindowStyle     = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(15000);
                return p.ExitCode == 0 && output.Contains(TaskName);
            }
        }
        catch { return false; }
    }

    static void SetupInteractive()
    {
        // Elevate the entire interactive session upfront
        if (!IsElevated())
        {
            Console.WriteLine("[INFO] Administrator privileges required. Elevating...");
            var selfPsi = new ProcessStartInfo
            {
                FileName = GetExePath(),
                Arguments = "setup",
                UseShellExecute = true,
                Verb = "runas",
            };
            try
            {
                var selfP = Process.Start(selfPsi);
                selfP.WaitForExit();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine("[ERR] Administrator privileges required.");
            }
            return;
        }

        bool installed = IsTaskInstalled();

        Console.WriteLine();
        Console.WriteLine("  ============================================");
        Console.WriteLine("    LocationGlue v" + Version + " - Setup");
        Console.WriteLine("    Keep Windows 11 location icon always visible");
        Console.WriteLine("  ============================================");
        Console.WriteLine();
        Console.WriteLine(installed
            ? "  Status: [INSTALLED]  (Task Scheduler: {0})"
            : "  Status: [NOT INSTALLED]", TaskName);
        Console.WriteLine();

        if (installed)
        {
            Console.WriteLine("  [U] Uninstall");
            Console.WriteLine("  [S] Status");
            Console.WriteLine("  [R] Reinstall");
            Console.WriteLine("  [Q] Quit");
        }
        else
        {
            Console.WriteLine("  [I] Install and start");
            Console.WriteLine("  [Q] Quit");
        }
        Console.WriteLine();

        string line = (Console.ReadLine() ?? "").Trim().ToUpper();
        Console.WriteLine();

        if (line == "I" && !installed)
        {
            // Stop any manually started instances first (no task exists yet)
            StopRunningInstances(Process.GetCurrentProcess().Id);
            Install();
            Console.WriteLine();
            Console.WriteLine("Starting now...");
            StartRunProcess();
            Console.WriteLine("[OK] LocationGlue is running.");
        }
        else if (line == "U" && installed)
        {
            Uninstall();
        }
        else if (line == "S" && installed)
        {
            Status();
        }
        else if (line == "R" && installed)
        {
            Uninstall();
            Install();
            Console.WriteLine();
            StartRunProcess();
            Console.WriteLine("[DONE] LocationGlue reinstalled and running.");
        }
        else if (line == "Q")
        {
            Console.WriteLine("Bye.");
        }
        else
        {
            Console.WriteLine("Invalid choice.");
        }

        Console.WriteLine();
        Console.Write("Press Enter to exit...");
        Console.ReadLine();
    }

    static void StartRunProcess()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = GetExePath(),
                Arguments = "run",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            Process.Start(psi);
        }
        catch { /* best effort */ }
    }

    static void PrintUsage()
    {
        Console.WriteLine("LocationGlue v" + Version + " — Keep location icon always visible (.NET Framework 4.8)");
        Console.WriteLine();
        Console.WriteLine("  LocationGlue.exe            Run foreground");
        Console.WriteLine("  LocationGlue.exe setup      Interactive setup menu");
        Console.WriteLine("  LocationGlue.exe install    Install scheduled task (auto-start at logon)");
        Console.WriteLine("  LocationGlue.exe uninstall  Remove scheduled task");
        Console.WriteLine("  LocationGlue.exe status     Show install & running status");
    }
}
