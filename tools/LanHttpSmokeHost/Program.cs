using System;
using System.Net;
using PatientAppointmentManager.LanSync;

namespace LanHttpSmokeHost
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string bindIp = args.Length > 0 ? args[0] : "192.168.7.46";
            int port = 8765;
            if (args.Length > 1 && (!int.TryParse(args[1], out port) || port < 1024 || port > 65535))
            {
                Console.Error.WriteLine("Cổng phải nằm trong khoảng 1024-65535.");
                return 2;
            }

            IPAddress address;
            if (!IPAddress.TryParse(bindIp, out address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            {
                Console.Error.WriteLine("Địa chỉ bind phải là IPv4 hợp lệ.");
                return 2;
            }

            string prefix = "http://" + address + ":" + port + "/api/v1/";
            string token = SyncClientRegistry.GenerateBearerToken();
            var options = new LanServerOptions
            {
                HttpPrefix = prefix,
                ProtectedToken = token,
                ClientId = "lan-http-smoke-test",
                Role = "admin",
                HealthOnly = true
            };

            try
            {
                using (var server = new LanApiServer(options))
                {
                    server.Start();
                    Console.WriteLine("LAN HTTP HEALTH-ONLY TEST HOST");
                    Console.WriteLine("Endpoint: " + prefix + "health");
                    Console.WriteLine("Bearer token (chi dung cho bai test nay):");
                    Console.WriteLine(token);
                    Console.WriteLine();
                    Console.WriteLine("Host chi tra loi /health. Cac API khac deu tra 404.");
                    Console.WriteLine("Nhan Enter de dung may chu.");
                    Console.ReadLine();
                    server.Stop();
                }
                return 0;
            }
            catch (HttpListenerException ex)
            {
                Console.Error.WriteLine("Khong khoi dong duoc HTTP listener: " + ex.Message);
                Console.Error.WriteLine("Kiem tra URL ACL cho prefix: " + prefix);
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Loi khoi dong: " + ex.Message);
                return 1;
            }
        }
    }
}