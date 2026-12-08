using System;
using System.IO;
using System.Globalization;
using System.Threading;
using System.Text;
using System.Windows;
using CefSharp;

namespace PatientAppointmentManager
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            var viCulture = new CultureInfo("vi-VN");
            viCulture.DateTimeFormat.ShortDatePattern = "dd/MM/yy";
            Thread.CurrentThread.CurrentCulture = viCulture;
            Thread.CurrentThread.CurrentUICulture = viCulture;
            CultureInfo.DefaultThreadCurrentCulture = viCulture;
            CultureInfo.DefaultThreadCurrentUICulture = viCulture;

            var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            var cacheFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PatientAppointmentManager",
                "CefCache");

            try
            {
                Directory.CreateDirectory(cacheFolder);

                var requiredFiles = new[]
                {
                    "CefSharp.dll", "CefSharp.Core.dll", "CefSharp.Core.Runtime.dll",
                    "CefSharp.Wpf.dll", "CefSharp.BrowserSubprocess.exe",
                    "CefSharp.BrowserSubprocess.Core.dll", "libcef.dll",
                    "chrome_elf.dll", "icudtl.dat", "resources.pak"
                };

                var missingFiles = new StringBuilder();
                foreach (var file in requiredFiles)
                {
                    if (!File.Exists(Path.Combine(baseDirectory, file)))
                        missingFiles.AppendLine(file);
                }

                if (missingFiles.Length > 0)
                    throw new FileNotFoundException(
                        "Bộ cài thiếu thành phần CefSharp:\r\n" + missingFiles);

                var settings = new CefSharp.Wpf.CefSettings
                {
                    CachePath = cacheFolder,
                    LogSeverity = LogSeverity.Warning,
                    BrowserSubprocessPath = Path.Combine(baseDirectory, "CefSharp.BrowserSubprocess.exe")
                };

                // Chromium 109 là phiên bản cuối hỗ trợ Windows 7.
                if (!Cef.Initialize(settings, performDependencyCheck: true, browserProcessHandler: null))
                    throw new InvalidOperationException(
                        "Cef.Initialize trả về false. Kiểm tra Microsoft Visual C++ Redistributable 2015-2022 x64 và các thư viện native.");
            }
            catch (Exception ex)
            {
                var logDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PatientAppointmentManager", "Logs");
                var logPath = Path.Combine(logDirectory, "startup-error.log");

                try
                {
                    Directory.CreateDirectory(logDirectory);
                    File.WriteAllText(
                        logPath,
                        "Time: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine +
                        "OS: " + Environment.OSVersion + Environment.NewLine +
                        "64-bit OS: " + Environment.Is64BitOperatingSystem + Environment.NewLine +
                        "64-bit process: " + Environment.Is64BitProcess + Environment.NewLine +
                        "Base directory: " + baseDirectory + Environment.NewLine +
                        "Exception:" + Environment.NewLine + ex,
                        Encoding.UTF8);
                }
                catch { }

                MessageBox.Show(
                    "Sổ hẹn BN không thể khởi tạo Chromium.\n\n" +
                    ex.GetType().FullName + ": " + ex.Message + "\n\n" +
                    "Nhật ký chi tiết: " + logPath,
                    "Lỗi khởi động Sổ hẹn BN",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                Shutdown(-1);
                return;
            }

            base.OnStartup(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (Cef.IsInitialized)
                Cef.Shutdown();

            base.OnExit(e);
        }
    }
}