using System;
using System.Diagnostics;
using System.Data.SQLite;
using System.IO;
using System.Threading;

namespace SqliteCrashHarness
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            try
            {
                if (args.Length > 0 && args[0] == "--child")
                    return RunChild(args);

                RunCrashCase("DELETE");
                RunCrashCase("WAL");
                Console.WriteLine("PASS: process-crash recovery verified for DELETE and WAL modes.");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FAIL: " + ex);
                return 1;
            }
        }

        private static int RunChild(string[] args)
        {
            if (args.Length != 5)
                throw new ArgumentException("Invalid child arguments.");

            string databasePath = args[1];
            string readyPath = args[2];
            string journalMode = args[4];
            string connectionString = BuildConnectionString(databasePath);

            using (var connection = new SQLiteConnection(connectionString))
            {
                connection.Open();
                using (var transaction = connection.BeginTransaction())
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "INSERT INTO CrashProbe(Value) VALUES(@value)";
                    command.Parameters.AddWithValue("@value", "UNCOMMITTED-" + journalMode);
                    command.ExecuteNonQuery();

                    // The ready signal is emitted only after BEGIN and the uncommitted
                    // write have completed. The child then remains blocked with the
                    // transaction and connection alive until the parent kills it.
                    File.WriteAllText(readyPath, Process.GetCurrentProcess().Id.ToString());
                    Thread.Sleep(Timeout.Infinite);
                }
            }
            return 0;
        }

        private static void RunCrashCase(string journalMode)
        {
            string root = Path.Combine(Path.GetTempPath(), "SoHenBN-SqliteCrash-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            string databasePath = Path.Combine(root, "crash-test.db");
            string readyPath = Path.Combine(root, "child-ready.txt");
            string releasePath = Path.Combine(root, "unused-release.txt");
            Process child = null;

            try
            {
                InitializeDatabase(databasePath, journalMode);
                var start = new ProcessStartInfo
                {
                    FileName = Process.GetCurrentProcess().MainModule.FileName,
                    Arguments = "--child " + Quote(databasePath) + " " + Quote(readyPath) + " " +
                        Quote(releasePath) + " " + Quote(journalMode),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
                };

                child = Process.Start(start);
                if (child == null)
                    throw new InvalidOperationException("Could not start crash-test child.");

                if (!WaitForFile(readyPath, 15000))
                    throw new TimeoutException("Child did not confirm an open transaction for " + journalMode + ".");

                int signaledPid = int.Parse(File.ReadAllText(readyPath));
                if (child.HasExited || child.Id != signaledPid)
                    throw new InvalidOperationException("Child exited or PID evidence did not match before termination.");

                // At this point the child has executed an INSERT inside an open
                // SQLite transaction and is blocked before Commit/Rollback.
                child.Kill();
                if (!child.WaitForExit(10000))
                    throw new TimeoutException("Child process could not be terminated.");

                child.Dispose();
                child = null;

                VerifyRecoveredDatabase(databasePath, journalMode);
                Console.WriteLine("PASS: " + journalMode + " mode recovered after killing PID recorded by the child.");
            }
            finally
            {
                // Never leave a helper process holding the isolated test database,
                // including when PID validation or the readiness timeout fails.
                if (child != null)
                {
                    try
                    {
                        if (!child.HasExited)
                        {
                            child.Kill();
                            child.WaitForExit(10000);
                        }
                    }
                    catch { }
                    child.Dispose();
                }

                // Delete only this harness's isolated temporary directory.
                try { Directory.Delete(root, true); } catch { }
            }
        }

        private static void InitializeDatabase(string databasePath, string journalMode)
        {
            using (var connection = new SQLiteConnection(BuildConnectionString(databasePath)))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA journal_mode=" + journalMode + ";";
                    string actualMode = Convert.ToString(command.ExecuteScalar());
                    if (!string.Equals(actualMode, journalMode, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("SQLite did not enable requested journal mode " + journalMode + ".");
                    command.CommandText = "CREATE TABLE CrashProbe(Value TEXT NOT NULL);";
                    command.ExecuteNonQuery();
                    command.CommandText = "INSERT INTO CrashProbe(Value) VALUES('COMMITTED-BASELINE');";
                    command.ExecuteNonQuery();
                }
            }
        }

        private static void VerifyRecoveredDatabase(string databasePath, string journalMode)
        {
            using (var connection = new SQLiteConnection(BuildConnectionString(databasePath)))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA integrity_check;";
                    string integrity = Convert.ToString(command.ExecuteScalar());
                    if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("integrity_check failed in " + journalMode + " mode: " + integrity);

                    command.CommandText = "SELECT COUNT(*) FROM CrashProbe WHERE Value='COMMITTED-BASELINE';";
                    if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                        throw new InvalidDataException("Committed baseline row was lost in " + journalMode + " mode.");

                    command.CommandText = "SELECT COUNT(*) FROM CrashProbe WHERE Value='UNCOMMITTED-" + journalMode + "';";
                    if (Convert.ToInt32(command.ExecuteScalar()) != 0)
                        throw new InvalidDataException("Uncommitted row survived process termination in " + journalMode + " mode.");
                }
            }
        }

        private static bool WaitForFile(string path, int timeoutMilliseconds)
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < timeoutMilliseconds)
            {
                if (File.Exists(path)) return true;
                Thread.Sleep(20);
            }
            return File.Exists(path);
        }

        private static string BuildConnectionString(string path)
        {
            return new SQLiteConnectionStringBuilder
            {
                DataSource = path,
                Version = 3,
                Pooling = false
            }.ToString();
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
    }
}