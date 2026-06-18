using RotinaClone.App.Helpers;
using System;

namespace RotinaClone.App
{
    public partial class App : System.Windows.Application
    {
        public App()
        {
            try
            {
                string systemDir = Environment.SystemDirectory;
                if (!string.IsNullOrEmpty(systemDir) && string.Equals(System.IO.Path.GetPathRoot(systemDir), @"X:\", StringComparison.OrdinalIgnoreCase))
                {
                    System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

                    // Set optimal screen resolution under WinPE
                    ResolutionHelper.SetOptimalResolution();

                    // Run wpeinit.exe to ensure storage drivers and WMI are initialized in WinPE
                    try
                    {
                        string wpeinitPath = System.IO.Path.Combine(systemDir, "wpeinit.exe");
                        if (System.IO.File.Exists(wpeinitPath))
                        {
                            var psi = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = wpeinitPath,
                                CreateNoWindow = true,
                                UseShellExecute = false
                            };
                            var process = System.Diagnostics.Process.Start(psi);
                            process?.WaitForExit();
                        }
                    }
                    catch (Exception ex)
                    {
                        LogHelper.AppendLog($"[WARNING] Falha ao executar wpeinit.exe em segundo plano: {ex.Message}");
                    }

                    // Run diskpart to online and rescan storage disks (SATA, NVMe, USB)
                    try
                    {
                        string diskpartPath = System.IO.Path.Combine(systemDir, "diskpart.exe");
                        if (System.IO.File.Exists(diskpartPath))
                        {
                            string tempScript = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "init_pe_disks.txt");
                            System.IO.File.WriteAllText(tempScript, "san policy=OnlineAll\r\nrescan\r\n");
                            var psi = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = diskpartPath,
                                Arguments = $"/s \"{tempScript}\"",
                                CreateNoWindow = true,
                                UseShellExecute = false
                            };
                            var process = System.Diagnostics.Process.Start(psi);
                            process?.WaitForExit();
                            try { System.IO.File.Delete(tempScript); } catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogHelper.AppendLog($"[WARNING] Falha ao executar diskpart init em segundo plano: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.AppendLog($"[WARNING] Falha ao definir modo de renderização por software ou wpeinit: {ex.Message}");
            }

            this.DispatcherUnhandledException += App_DispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        }

        private void App_DispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            LogHelper.AppendLog($"[UNHANDLED EXCEPTION] {e.Exception.Message}\n{e.Exception.StackTrace}");
            e.Handled = true;
        }

        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception ex)
            {
                LogHelper.AppendLog($"[UNHANDLED DOMAIN EXCEPTION] {ex.Message}\n{ex.StackTrace}");
            }
        }

        private void TaskScheduler_UnobservedTaskException(object? sender, System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
        {
            LogHelper.AppendLog($"[UNOBSERVED TASK EXCEPTION] {e.Exception.Message}\n{e.Exception.StackTrace}");
            e.SetObserved();
        }
    }
}
