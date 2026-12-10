using System.Collections.Generic;
using Xunit;
using RotinaClone.Application.Cloning;
using RotinaClone.Domain.Models;
using RotinaClone.Infrastructure.Native;
using RotinaClone.Infrastructure.Services;

namespace RotinaClone.Tests
{
    public class CloningTests
    {
        private const long GiB = 1024L * 1024 * 1024;

        [Fact]
        public void TestCloneOptionsDefaultValues()
        {
            var options = new CloneOptions();

            Assert.True(options.IsSimulation);
            Assert.True(options.IsIntelligent);
            Assert.False(options.IsSectorBySector);
            Assert.True(options.ResizePartitions);
            Assert.Equal(BootMode.Auto, options.TargetBootMode);
            Assert.True(options.UseVss);
            Assert.True(options.Align4K);
        }

        [Fact]
        public void TestPartitionInfoCalculation()
        {
            var partition = new PartitionInfo
            {
                TotalSize = 100L * GiB,
                UsedSize = 30L * GiB
            };

            Assert.Equal(100.0, partition.TotalSizeGB);
            Assert.Equal(30.0, partition.UsedSizeGB);
            Assert.Equal(70.0, partition.FreeSizeGB);
            Assert.Equal(30.0, partition.UsedPercent);
        }

        [Fact]
        public void TestAutoResize_512GB_To_1TB_UefiMode()
        {
            var sources = new List<SourcePartitionSpec>
            {
                new SourcePartitionSpec
                {
                    DriveLetter = "C:",
                    Label = "Windows",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = 476L * GiB,
                    UsedSizeBytes = 120L * GiB,
                    IsWindowsOs = true
                }
            };

            long dest1TB = 931L * GiB;
            var plan = PartitionLayoutPlanner.BuildPlan(sources, dest1TB, BootMode.Uefi, resizePartitions: true, isWindowsDisk: true);
            plan.BootPartitionTempLetter = "S";
            plan.DataPartitions[0].AssignedTempLetter = "T";

            Assert.True(plan.IsValid);
            Assert.Equal("GPT", plan.PartitionStyle);
            Assert.Single(plan.DataPartitions);
            Assert.True(plan.DataPartitions[0].UseRemainingSpace);
            // Must expand far beyond the original 476GB to nearly the full 931GB
            Assert.True(plan.DataPartitions[0].TargetSizeBytes > 930L * GiB);

            string script = PartitionLayoutPlanner.GenerateDiskpartScript(1, plan, align4K: true);
            Assert.Contains("convert gpt", script);
            Assert.Contains("create partition efi size=260", script);
            Assert.Contains("create partition msr size=16", script);
            Assert.Contains("create partition primary align=1024", script);
            Assert.DoesNotContain("active", script);
        }

        [Fact]
        public void TestAutoResize_512GB_To_1TB_CsmMode()
        {
            var sources = new List<SourcePartitionSpec>
            {
                new SourcePartitionSpec
                {
                    DriveLetter = "C:",
                    Label = "Windows",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = 476L * GiB,
                    UsedSizeBytes = 120L * GiB,
                    IsWindowsOs = true
                }
            };

            long dest1TB = 931L * GiB;
            var plan = PartitionLayoutPlanner.BuildPlan(sources, dest1TB, BootMode.Csm, resizePartitions: true, isWindowsDisk: true);
            plan.BootPartitionTempLetter = "S";
            plan.DataPartitions[0].AssignedTempLetter = "T";

            Assert.True(plan.IsValid);
            Assert.Equal("MBR", plan.PartitionStyle);
            Assert.True(plan.DataPartitions[0].UseRemainingSpace);
            Assert.True(plan.DataPartitions[0].TargetSizeBytes > 930L * GiB);

            string script = PartitionLayoutPlanner.GenerateDiskpartScript(1, plan, align4K: true);
            Assert.Contains("convert mbr", script);
            Assert.Contains("create partition primary size=500 align=1024", script);
            Assert.Contains("active", script);
            Assert.DoesNotContain("create partition efi", script);
        }

        [Fact]
        public void TestNoResize_512GB_To_1TB_PreservesOriginalSize()
        {
            var sources = new List<SourcePartitionSpec>
            {
                new SourcePartitionSpec
                {
                    DriveLetter = "C:",
                    Label = "Windows",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = 476L * GiB,
                    UsedSizeBytes = 120L * GiB,
                    IsWindowsOs = true
                }
            };

            long dest1TB = 931L * GiB;
            var plan = PartitionLayoutPlanner.BuildPlan(sources, dest1TB, BootMode.Uefi, resizePartitions: false, isWindowsDisk: true);

            Assert.True(plan.IsValid);
            Assert.False(plan.DataPartitions[0].UseRemainingSpace);
            Assert.Equal(476L * GiB, plan.DataPartitions[0].TargetSizeBytes);

            string script = PartitionLayoutPlanner.GenerateDiskpartScript(1, plan, align4K: true);
            Assert.Contains($"create partition primary size={476L * 1024}", script);
        }

        [Fact]
        public void TestAutoResize_MultiplePartitions_ProportionalExpansion()
        {
            var sources = new List<SourcePartitionSpec>
            {
                new SourcePartitionSpec
                {
                    DriveLetter = "C:",
                    Label = "OS",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = 200L * GiB,
                    UsedSizeBytes = 80L * GiB,
                    IsWindowsOs = true
                },
                new SourcePartitionSpec
                {
                    DriveLetter = "D:",
                    Label = "Dados",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = 250L * GiB,
                    UsedSizeBytes = 100L * GiB,
                    IsWindowsOs = false
                }
            };

            long dest1TB = 900L * GiB;
            var plan = PartitionLayoutPlanner.BuildPlan(sources, dest1TB, BootMode.Uefi, resizePartitions: true, isWindowsDisk: true);

            Assert.True(plan.IsValid);
            Assert.Equal(2, plan.DataPartitions.Count);
            Assert.False(plan.DataPartitions[0].UseRemainingSpace);
            Assert.True(plan.DataPartitions[1].UseRemainingSpace);
            Assert.True(plan.DataPartitions[0].TargetSizeBytes > 350L * GiB);
            Assert.True(plan.DataPartitions[1].TargetSizeBytes > 450L * GiB);
        }

        [Fact]
        public void TestAutoResize_FailsWhenUsedDataExceedsTargetDisk()
        {
            var sources = new List<SourcePartitionSpec>
            {
                new SourcePartitionSpec
                {
                    DriveLetter = "C:",
                    Label = "OS",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = 900L * GiB,
                    UsedSizeBytes = 600L * GiB,
                    IsWindowsOs = true
                }
            };

            long dest512GB = 476L * GiB;
            var plan = PartitionLayoutPlanner.BuildPlan(sources, dest512GB, BootMode.Uefi, resizePartitions: true, isWindowsDisk: true);

            Assert.False(plan.IsValid);
            Assert.False(string.IsNullOrWhiteSpace(plan.ValidationError));
        }

        [Fact]
        public void TestBootModeResolution()
        {
            Assert.Equal(BootMode.Uefi, BootEnvironmentHelper.ResolveBootMode(BootMode.Uefi));
            Assert.Equal(BootMode.Csm, BootEnvironmentHelper.ResolveBootMode(BootMode.Csm));
            var autoResolved = BootEnvironmentHelper.ResolveBootMode(BootMode.Auto);
            Assert.True(autoResolved == BootMode.Uefi || autoResolved == BootMode.Csm);
        }

        [Fact]
        public void TestProgressEstimator_CountsDownSmoothlyAndParsesRobocopyBytes()
        {
            Assert.Equal(1048576L, CloneProgressEstimator.TryParseRobocopyFileBytes("     1048576\tC:\\Windows\\System32\\kernel32.dll"));
            Assert.Equal(0L, CloneProgressEstimator.TryParseRobocopyFileBytes("   Some status line without size"));

            var estimator = new CloneProgressEstimator();
            long total = 100L * 1024 * 1024; // 100 MB

            // 10 MB copied in 1s -> ~9s remaining
            estimator.Update(10L * 1024 * 1024, total, 1.0);
            Assert.True(estimator.HasEstimate);
            double etaAt1s = estimator.EstimatedTimeRemaining.TotalSeconds;
            Assert.InRange(etaAt1s, 7.0, 11.0);

            // Pause in disk flush for 2 seconds -> must count DOWN smoothly, never freeze or jump UP
            estimator.Update(10L * 1024 * 1024, total, 3.0);
            double etaAt3s = estimator.EstimatedTimeRemaining.TotalSeconds;
            Assert.True(etaAt3s < etaAt1s);

            // Completed -> ETA must be 0
            estimator.Update(total, total, 10.0);
            Assert.Equal(TimeSpan.Zero, estimator.EstimatedTimeRemaining);

            // Weighted progress must never report 00:00:00 while work still remains
            var weightedEst = new CloneProgressEstimator();
            weightedEst.UpdateWithProgress(50L * 1024 * 1024, total, 0.50, 5.0);
            Assert.True(weightedEst.EstimatedTimeRemaining.TotalSeconds >= 3.0);
            weightedEst.UpdateWithProgress(95L * 1024 * 1024, total, 0.95, 9.5);
            Assert.True(weightedEst.EstimatedTimeRemaining.TotalSeconds >= 0.4);
        }

        [Fact]
        public void TestSmtpValidationAndSecretProtection()
        {
            // Missing username & password must fail validation
            var incomplete = new SmtpSettings
            {
                IsEnabled = true,
                Server = "smtp.gmail.com",
                Port = 587,
                UseSsl = true,
                ToEmail = "alerts@example.com"
            };
            Assert.False(string.IsNullOrEmpty(EmailNotificationService.ValidateSettings(incomplete)));

            // Complete SMTP config passes validation
            incomplete.Username = "sender@example.com";
            incomplete.Password = "S3cretP@ss!";
            Assert.Equal(string.Empty, EmailNotificationService.ValidateSettings(incomplete));
            Assert.Equal("sender@example.com", incomplete.EffectiveFromEmail);

            // DPAPI protection roundtrip
            string protectedVal = EmailNotificationService.ProtectSecret("S3cretP@ss!");
            Assert.NotEqual("S3cretP@ss!", protectedVal);
            Assert.Equal("S3cretP@ss!", EmailNotificationService.UnprotectSecret(protectedVal));

            // Direct Send / Relay without authentication passes when FromEmail is provided
            var directSend = new SmtpSettings
            {
                IsEnabled = true,
                AuthMode = SmtpSettings.AuthModeNone,
                Server = EmailNotificationService.BuildDirectSendHostFromEmail("pedro@calculorotina.com"),
                Port = 25,
                UseSsl = true,
                RequiresAuth = false,
                FromEmail = "pedro@calculorotina.com",
                ToEmail = "pedro@calculorotina.com"
            };
            Assert.Equal("calculorotina-com.mail.protection.outlook.com", directSend.Server);
            Assert.Equal(string.Empty, EmailNotificationService.ValidateSettings(directSend));

            // Microsoft 365 OAuth2 Modern Auth validation
            var oauth = new SmtpSettings
            {
                IsEnabled = true,
                AuthMode = SmtpSettings.AuthModeOAuth2M365,
                OAuthTenantId = "calculorotina.com",
                OAuthClientId = "00000000-1111-2222-3333-444444444444",
                ToEmail = "pedro@calculorotina.com"
            };
            Assert.Equal(string.Empty, EmailNotificationService.ValidateSettings(oauth));

            // Friendly M365 SMTP AUTH disabled message
            string friendly = EmailNotificationService.FormatFriendlySmtpError(
                "5.7.57 Client not authenticated. Error: 535 5.7.139 Authentication unsuccessful, SmtpClientAuthentication is disabled for the Tenant.",
                "MustIssueStartTlsFirst");
            Assert.Contains("OAuth2", friendly);
            Assert.Contains("admin.microsoft.com", friendly);
        }

        [Fact]
        public void TestHighFidelityWindowsCloneHelpers()
        {
            // DISM percentage parser
            Assert.Equal(45.5, DismImageCloner.TryParseDismPercent("[==========================45.5%                          ]"));
            Assert.Equal(100.0, DismImageCloner.TryParseDismPercent("100.0%"));
            Assert.Equal(-1.0, DismImageCloner.TryParseDismPercent("Applying image..."));

            // DISM exclusion script excludes transient files & temp WIM without excluding ProgramData or WindowsApps
            string wimScript = DismImageCloner.GenerateWimExclusionScript();
            Assert.Contains("\\pagefile.sys", wimScript);
            Assert.Contains("\\RotinaClone_Temp_*.wim", wimScript);
            Assert.DoesNotContain("ProgramData", wimScript);
            Assert.DoesNotContain("WindowsApps", wimScript);

            // Robocopy NTFS args must preserve ACLs (/COPYALL), Backup privilege (/B), Dir attributes+EAs (/DCOPY:DATE),
            // Junctions (/SJ) and Symlinks (/SL), and NEVER use /XJ which drops AppExecLink reparse points!
            string ntfsArgs = IntelligentCloner.BuildRobocopyArgs("D:", "Y:", "NTFS");
            Assert.Contains("/B", ntfsArgs);
            Assert.Contains("/COPYALL", ntfsArgs);
            Assert.Contains("/DCOPY:DATE", ntfsArgs);
            Assert.Contains("/SJ", ntfsArgs);
            Assert.Contains("/SL", ntfsArgs);
            Assert.DoesNotContain("/XJ", ntfsArgs);
        }

        [Fact]
        public void TestSelectivePartitionCloning_WindowsOnlyAndDataOnly()
        {
            var allParts = new List<SourcePartitionSpec>
            {
                new SourcePartitionSpec
                {
                    PartitionIndex = 1,
                    DriveLetter = "C:",
                    Label = "Windows",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = 200L * GiB,
                    UsedSizeBytes = 70L * GiB,
                    IsWindowsOs = true
                },
                new SourcePartitionSpec
                {
                    PartitionIndex = 2,
                    DriveLetter = "D:",
                    Label = "Dados",
                    FileSystem = "NTFS",
                    OriginalSizeBytes = 700L * GiB,
                    UsedSizeBytes = 500L * GiB,
                    IsWindowsOs = false
                }
            };

            // 1. No selection -> returns all partitions
            var fullOptions = new CloneOptions();
            Assert.False(fullOptions.HasSelectivePartitions);
            Assert.Equal(2, PartitionLayoutPlanner.FilterSelectedPartitions(allParts, fullOptions).Count);

            // 2. Select ONLY Windows C: -> fits on a 256GB SSD even though D: has 500GB!
            var winOnlyOptions = new CloneOptions { SelectedDriveLetters = new List<string> { "C:" } };
            var winSelected = PartitionLayoutPlanner.FilterSelectedPartitions(allParts, winOnlyOptions);
            Assert.Single(winSelected);
            Assert.Equal("C:", winSelected[0].DriveLetter);

            var winPlan = PartitionLayoutPlanner.BuildPlan(winSelected, 240L * GiB, BootMode.Uefi, resizePartitions: true, isWindowsDisk: true);
            Assert.True(winPlan.IsValid);
            string winScript = PartitionLayoutPlanner.GenerateDiskpartScript(1, winPlan, align4K: true);
            Assert.Contains("create partition efi size=260", winScript);

            // 3. Select ONLY Data D: -> clones as pure data disk WITHOUT creating EFI/MSR boot partitions!
            var dataOnlyOptions = new CloneOptions { SelectedDriveLetters = new List<string> { "D:" } };
            var dataSelected = PartitionLayoutPlanner.FilterSelectedPartitions(allParts, dataOnlyOptions);
            Assert.Single(dataSelected);
            Assert.Equal("D:", dataSelected[0].DriveLetter);

            var dataPlan = PartitionLayoutPlanner.BuildPlan(dataSelected, 931L * GiB, BootMode.Uefi, resizePartitions: true, isWindowsDisk: false);
            Assert.True(dataPlan.IsValid);
            string dataScript = PartitionLayoutPlanner.GenerateDiskpartScript(1, dataPlan, align4K: true);
            Assert.DoesNotContain("create partition efi", dataScript);
            Assert.Contains("convert gpt", dataScript);
        }

        [Fact]
        public void TestVssDevicePathAndDismArgumentQuotingAndFreeLetters()
        {
            // VSS GLOBALROOT -> NT kernel device path for DefineDosDevice
            Assert.Equal(
                @"\Device\HarddiskVolumeShadowCopy23",
                VssShadowSession.ExtractNtDevicePath(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy23"));

            // DISM directory arg formatting never emits broken trailing \" escape
            Assert.Equal(@"V:\", DismImageCloner.FormatDismDirArg(@"V:\"));
            Assert.Equal(@"Y:\", DismImageCloner.FormatDismDirArg("Y:"));
            Assert.Equal("\"C:\\Users\\Test User\\VSS\\\\\"", DismImageCloner.FormatDismDirArg(@"C:\Users\Test User\VSS"));

            // Allocated temporary letters must never include X (reserved for WinPE) or C
            var freeLetters = DiskBootAndResizeHelper.AllocateFreeDriveLetters(10);
            Assert.DoesNotContain("X", freeLetters);
            Assert.DoesNotContain("C", freeLetters);
        }

        [Fact]
        public async Task TestWindowsNativeFileCloner_PreservesHiddenFilesHardlinksAndReportsLiveProgress()
        {
            string baseTemp = Path.Combine(Path.GetTempPath(), $"rotinaclone_native_test_{Guid.NewGuid():N}");
            string srcDir = Path.Combine(baseTemp, "src");
            string dstDir = Path.Combine(baseTemp, "dst");

            try
            {
                Directory.CreateDirectory(srcDir);
                Directory.CreateDirectory(dstDir);

                // 1. Hidden + System folder (like C:\ProgramData)
                string hiddenDir = Path.Combine(srcDir, "ProgramDataMock");
                Directory.CreateDirectory(hiddenDir);
                string hiddenFile = Path.Combine(hiddenDir, "package.dat");
                File.WriteAllText(hiddenFile, "MicrosoftWindows.CrossDevice payload");
                File.SetAttributes(hiddenFile, FileAttributes.Hidden | FileAttributes.System);
                File.SetAttributes(hiddenDir, FileAttributes.Hidden | FileAttributes.System | FileAttributes.Directory);

                // 2. Normal file + Hardlink (like C:\Windows\WinSxS)
                string origFile = Path.Combine(srcDir, "winsxs_a.bin");
                string linkFile = Path.Combine(srcDir, "winsxs_b.bin");
                File.WriteAllBytes(origFile, new byte[8192]);
                bool linkCreated = CreateHardLinkForTest(linkFile, origFile, IntPtr.Zero);

                int progressCalls = 0;
                var logs = new List<string>();

                // Verify path classification for fast-path vs full Package/AppX fidelity & WinSxS leaf skipping
                Assert.True(WindowsNativeFileCloner.IsWindowsSystemOrPackagePath(@"\Program Files\WindowsApps\MicrosoftWindows.CrossDevice"));
                Assert.True(WindowsNativeFileCloner.IsWindowsSystemOrPackagePath(@"\ProgramData\Packages\TestPkg"));
                Assert.True(WindowsNativeFileCloner.IsWindowsSystemOrPackagePath(@"\Windows\SystemApps\Microsoft.Windows.StartMenuExperienceHost"));
                Assert.True(WindowsNativeFileCloner.IsWindowsSystemOrPackagePath(@"\Users\Pedro\AppData\Local\Microsoft\WindowsApps"));
                Assert.False(WindowsNativeFileCloner.IsWindowsSystemOrPackagePath(@"\Users\Pedro\Documents\Projects\js\nls\en-il"));

                Assert.True(WindowsNativeFileCloner.NeedsDirectoryAclFinalization(@"\Windows\WinSxS"));
                Assert.False(WindowsNativeFileCloner.NeedsDirectoryAclFinalization(@"\Windows\WinSxS\amd64_microsoft-windows-foo_123"));

                var res = await WindowsNativeFileCloner.CloneDirectoryTreeAsync(
                    srcDir,
                    dstDir,
                    estimatedTotalBytes: 16384,
                    preserveNtfsSecurity: true,
                    progressCallback: (copied, total, progress, op) => progressCalls++,
                    log: msg => logs.Add(msg),
                    cancellationToken: CancellationToken.None,
                    maxWorkers: 2,
                    checkAllHardlinks: true);

                Assert.True(res.Success, res.Message);
                Assert.True(res.FilesCopied >= 3);
                Assert.True(res.BytesCopied > 0);
                Assert.True(res.BytesCopied <= res.TotalLogicalBytes);
                Assert.True(progressCalls >= 1);

                // Verify hidden folder & hidden file preserved
                string dstHiddenDir = Path.Combine(dstDir, "ProgramDataMock");
                string dstHiddenFile = Path.Combine(dstHiddenDir, "package.dat");
                Assert.True(Directory.Exists(dstHiddenDir));
                Assert.True(File.Exists(dstHiddenFile));
                Assert.Equal("MicrosoftWindows.CrossDevice payload", File.ReadAllText(dstHiddenFile));
                Assert.True((File.GetAttributes(dstHiddenDir) & FileAttributes.Hidden) != 0);
                Assert.True((File.GetAttributes(dstHiddenFile) & FileAttributes.Hidden) != 0);

                // Verify hardlink preserved
                if (linkCreated)
                {
                    Assert.True(res.HardlinksCreated >= 1);
                    Assert.True(File.Exists(Path.Combine(dstDir, "winsxs_b.bin")));
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(baseTemp))
                    {
                        foreach (var f in Directory.GetFiles(baseTemp, "*", SearchOption.AllDirectories))
                            File.SetAttributes(f, FileAttributes.Normal);
                        foreach (var d in Directory.GetDirectories(baseTemp, "*", SearchOption.AllDirectories))
                            File.SetAttributes(d, FileAttributes.Normal);
                        Directory.Delete(baseTemp, true);
                    }
                }
                catch { }
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool CreateHardLinkForTest(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
    }
}
