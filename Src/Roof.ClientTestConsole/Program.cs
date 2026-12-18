using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Roof.Common;
using Roof.Common.Networking;
using System.Net.NetworkInformation;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Roof.Common.Tools;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Roof.Common.Networking.RoofData;
using Roof.Common.Networking.RNMS.WebSocket;
using Roof.Common.Networking.RNMS;
using Roof.Client;
using Roof.Client.Managers;
using System.ComponentModel;
using System.Reflection;

namespace Roof.ClientTestConsole
{
    /// <summary>
    /// CLI app for producing terminal-level results before going into the actual production GUI app (RoofDeck).
    /// </summary>
    class Program
    {
        internal static string Version
        {
            get
            {
                var assembly = Assembly.GetExecutingAssembly();
                var infoVersionAttribute = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
                string version = infoVersionAttribute?.InformationalVersion ?? "Version not found";
                return version;
            }
        }
        
        static async Task Main(string[] args)
        {
            if (args is ["--test"] or ["--test", "managed" or "saved"])
            {
                await RunVmTest(args);
                return;
            }

            Logger.Log("Starting main system loop...");

            var nw = await Common.Networking.NetworkManager.GetAllLocalNetworkDeviceIPAddresses();

            foreach ( var ip in nw )
                Console.WriteLine(ip);

            /*bool listner = false;

            var nmp = new NetworkMessageProvider();
            
            if(listner)
                await nmp.Initialize(RNMSNetworkProtocols.MANAGED_TCP, true, "", 6969);
            else
                await nmp.Initialize(RNMSNetworkProtocols.MANAGED_TCP, false, "127.0.0.1", 6969);

            nmp.OnClientConnected += (sender, point) =>
            {
                Console.WriteLine("Client connected");
            };

            nmp.OnClientDisconnected += (sender, point) =>
            {
                Console.WriteLine("Client disconnected");
            };

            nmp.OnMessageReceived += (sender, point) =>
            {
                Console.WriteLine($"Message received: {point}");
            };

            if (!listner)
            {
                while (nmp.GetProvider() == null)
                {
                    Console.WriteLine("nmp null");
                }
                
                nmp.SendMessage("Hello World!");
            }*/
            
            while (true)
            {
                await Task.Delay(10);
            }
        }

        private const string CLIENT_ID = "0123456789abcdef0123456789abcdef";
        private const string CONFIGURATION_FILE_PATH = "roof_config/config.json";
        private const string EXPECTED_STATE_PATH = "/tmp/roof-expected";
        private const int PRESENCE_BEAM_PORT = 6969;
        private const int CLIENT_TCP_PORT = 8671;

        private readonly Channel<RoofNetworkNativeResponsePacket> _replies =
            Channel.CreateUnbounded<RoofNetworkNativeResponsePacket>();

        private static async Task RunVmTest(string[] args)
        {
            try
            {
                if (!OperatingSystem.IsLinux() || Environment.CurrentDirectory != "/roof" ||
                    Environment.GetEnvironmentVariable("ROOF_VM_TEST") != "1")
                {
                    throw new InvalidOperationException("Run the test through VMTesting.");
                }

                switch (args)
                {
                    case ["--test", "managed"]:
                        PrepareManagedInstallation();
                        break;
                    case ["--test", "saved"]:
                        VerifyShutdown();
                        break;
                    default:
                        await new Program().TestEngine();
                        break;
                }
            }
            catch (Exception ex)
            {
                // Only our assertions contain safe diagnostics. Never print a packet or key.
                string reason = ex is InvalidDataException or TimeoutException ? ex.Message : ex.GetType().Name;
                Logger.Log($"[Roof.ClientTestConsole] VM test failed. {reason}", LogSeverity.Danger);
                Environment.ExitCode = 1;
            }
        }

        private static void Check(bool success, string failure)
        {
            if (!success)
                throw new InvalidDataException(failure);
        }

        private static (string Key, string IV) ReadKey(string name)
        {
            string directory = File.Exists("keys/roof_config.key") ? "keys" : "/etc/Roof/keys";
            byte[] bytes = File.ReadAllBytes(Path.Combine(directory, name + ".key"));
            Check(bytes.Length == 48, $"Expected a 48-byte key file. Found {bytes.Length} bytes.");
            return (Convert.ToBase64String(bytes[..32]), Convert.ToBase64String(bytes[32..]));
        }

        // Schema 3 hashes the indented document with Sha256FileHash omitted.
        private static string ComputeConfigurationHash(JsonObject configuration)
        {
            string json = configuration.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            return Security.SHA256.ComputeSha256Hash(json);
        }

        private static JsonObject ReadConfiguration()
        {
            var (key, iv) = ReadKey("roof_config");
            byte[] bytes = File.ReadAllBytes(CONFIGURATION_FILE_PATH);
            string json = Security.AES256.ManagedNetworkDecrypt(key, iv, bytes, bytes.Length);
            var configuration = JsonNode.Parse(json)?.AsObject()
                ?? throw new InvalidDataException("Expected a configuration object.");

            Check(configuration["SchemaVersion"]?.GetValue<int>() == 3, "Expected configuration schema 3.");
            Check(configuration.Remove("Sha256FileHash", out var hash), "Missing configuration integrity hash.");
            Check(hash?.GetValue<string>() == ComputeConfigurationHash(configuration), "Configuration hash mismatch.");
            return configuration;
        }

        // Convert only the stopped, single-client installation in the Pi test volume.
        private static void PrepareManagedInstallation()
        {
            var configuration = ReadConfiguration();
            var clients = configuration["RegisteredClients"]?.AsObject();
            var client = clients?[CLIENT_ID]?.AsObject();
            if (configuration["ManageHost"]?.GetValue<bool>() != false || clients?.Count != 1 || client == null)
                throw new InvalidDataException("Expected one enrolled VM client in independent mode.");

            configuration["ManageHost"] = true;
            client["OSSystemUsername"] = "roof";
            configuration.Insert(0, "Sha256FileHash", ComputeConfigurationHash(configuration));

            var (key, iv) = ReadKey("roof_config");
            string json = configuration.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            byte[] encrypted = Security.AES256.ManagedNetworkEncrypt(key, iv, json);
            string temporaryPath = CONFIGURATION_FILE_PATH + ".tmp";
            File.WriteAllBytes(temporaryPath, encrypted);
            File.Move(temporaryPath, CONFIGURATION_FILE_PATH, true);
        }

        private static void VerifyShutdown()
        {
            var configuration = ReadConfiguration();
            string roofID = configuration["RoofIdentifier"]!.GetValue<string>();
            int count = configuration["RegisteredClients"]![CLIENT_ID]!["AccessCount"]!.GetValue<int>();
            bool manageHost = configuration["ManageHost"]!.GetValue<bool>();
            Check($"{roofID} {count} {manageHost}" == File.ReadAllText(EXPECTED_STATE_PATH),
                $"Shutdown changed the installation ID, access count or host mode unexpectedly. Saved count was {count}.");
            Logger.Log($"PASS {roofID} ManageHost={manageHost} saved count={count}");
        }

        private static async Task WaitForListeners()
        {
            using var udp = new UdpClient();
            udp.Connect(IPAddress.Loopback, PRESENCE_BEAM_PORT);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));

            while (!timeout.IsCancellationRequested)
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                attempt.CancelAfter(300);
                try
                {
                    await udp.SendAsync("ROOF_PRESENCE_BEAM"u8.ToArray());
                    var reply = await udp.ReceiveAsync(attempt.Token);
                    Check(Encoding.ASCII.GetString(reply.Buffer) == "ROOF_PRESENCE_BEAM_ALIVE",
                        "Unexpected UDP presence response.");

                    using var tcp = new TcpClient();
                    await tcp.ConnectAsync(IPAddress.Loopback, CLIENT_TCP_PORT, attempt.Token);
                    return;
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested)
                {
                    // The listeners start asynchronously and can become ready at different times.
                }
                catch (SocketException)
                {
                    await Task.Delay(100);
                }
            }

            throw new TimeoutException("UDP discovery and TCP connection did not both succeed within 45 seconds.");
        }

        private async Task TestEngine()
        {
            await WaitForListeners();
            var configuration = ReadConfiguration();
            string roofID = configuration["RoofIdentifier"]!.GetValue<string>();
            bool manageHost = configuration["ManageHost"]!.GetValue<bool>();
            var client = configuration["RegisteredClients"]![CLIENT_ID];
            Check(Guid.TryParseExact(roofID, "N", out _), "Expected a 32-digit installation ID.");

            EntryPoint.RoofClientRegistrationCallback += ReceivePacket;
            EntryPoint.RoofCommandExecutionCallback += ReceivePacket;
            try
            {
                var initialized = await EntryPoint.Initialize();
                Check(initialized.Status, "Roof.Client failed to initialize.");
                await EntryPoint.InitializeNetworkMessageProvider(IPAddress.Loopback.ToString());

                if (client == null)
                {
                    Check(!manageHost && configuration["HasCompletedInitialSetup"]?.GetValue<bool>() == false,
                        "The existing installation is missing its test client.");
                    await RegisterClient();
                }

                await AuthenticateClient(roofID, manageHost);

                await TestStorage(manageHost, client != null);
                int accessCount = client?["AccessCount"]?.GetValue<int>() ?? 1;
                File.WriteAllText(EXPECTED_STATE_PATH, $"{roofID} {accessCount + 1} {manageHost}");
            }
            finally
            {
                EntryPoint.Dispose();
            }
        }

        private void ReceivePacket(RoofNetworkNativeResponsePacket packet)
        {
            _replies.Writer.TryWrite(packet);
        }

        private async Task<RoofNetworkNativeResponsePacket> ReceiveResponse(string operation)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                return await _replies.Reader.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw new TimeoutException($"{operation} received no reply within 10 seconds.");
            }
        }

        private static RoofNetworkNativeRequestPacket CreateRequest(params string[] requests)
        {
            return new RoofNetworkNativeRequestPacket
            {
                ClientID = CLIENT_ID,
                RoofIP = IPAddress.Loopback.ToString(),
                Requests = [.. requests]
            };
        }

        private async Task RegisterClient()
        {
            var sent = await InstallationManager.RegisterClientToRoof(CreateRequest());
            Check(sent.Status, "Failed to send enrolment request.");
            var reply = await ReceiveResponse("Enrolment");
            Check(reply.Status && reply.Responses is [_, _], "Expected the enrolled client key and IV.");
            Check(ReadKey(CLIENT_ID) == (reply.Responses[0], reply.Responses[1]),
                "The saved client key or IV differs from the enrolment response.");
        }

        private async Task AuthenticateClient(string roofID, bool manageHost)
        {
            // Neither invalid request should produce a reply before the first valid command.
            var (key, iv) = ReadKey(CLIENT_ID);
            EntryPoint.SetEncryptionInfo(Convert.ToBase64String(new byte[32]), iv);
            var sent = await EntryPoint.ExecuteRoofCommand(CreateRequest("CONNECT"));
            Check(sent.Status, "Failed to send the wrong-key test request.");

            EntryPoint.SetEncryptionInfo(key, iv);
            var wrongClient = CreateRequest("CONNECT");
            wrongClient.ClientID = "fedcba9876543210fedcba9876543210";
            sent = await EntryPoint.ExecuteRoofCommand(wrongClient);
            Check(sent.Status, "Failed to send the mismatched client ID.");

            // Reject host requests even before CONNECT initialises client storage.
            if (!manageHost)
                await VerifyHostCommandRejections();

            var response = await ExecuteCommand("GET_ROOFID");
            Check(response is [_, var id] && id == roofID, "GET_ROOFID returned a different installation ID.");
            await ExecuteCommand("CONNECT");
        }

        private async Task<List<string>> ExecuteCommand(string command, params string[] arguments)
        {
            var reply = await SendCommand(command, arguments);
            Check(reply.Status, $"{command} returned failure.");
            return reply.Responses;
        }

        private async Task<RoofNetworkNativeResponsePacket> SendCommand(string command, string[] arguments)
        {
            var sent = await EntryPoint.ExecuteRoofCommand(CreateRequest([command, .. arguments]));
            Check(sent.Status, $"Failed to send {command}.");
            var reply = await ReceiveResponse(command);
            Check(reply.Responses is [var result, ..] && result == command.ToUpperInvariant() + "_COMMAND_RESULT",
                $"Expected {command}_COMMAND_RESULT as the first response.");
            return reply;
        }

        private async Task VerifyHostCommandRejections()
        {
            string[] commands =
            [
                "get_wifi_list", "ROTATE_ROOTPASSWORD", "ROTATE_CLIENTPASSWORD", "GET_WIFI_LIST", "GET_CURRENT_WIFI",
                "FORGET_CURRENT_WIFI", "RESTART_ROOF", "CREATE_ROOF_USER", "CONNECT_TO_WIFI"
            ];

            foreach (string command in commands)
            {
                string[] arguments = command is "CREATE_ROOF_USER" or "CONNECT_TO_WIFI" ? ["roof", "synthetic"] : [];
                var reply = await SendCommand(command, arguments);
                Check(!reply.Status && reply.Responses is [_, "Host management is disabled."],
                    $"{command} did not return the expected host management rejection.");
            }
        }

        private static string SerializeDirectory(string home, string name, string parentHash)
        {
            var directory = new RoofDirectoryData
            {
                Name = name,
                Path = Path.Combine(home, name),
                ParentDirectory = parentHash
            };
            return JsonSerializer.Serialize(directory, RoofDirectoryDataJSONContext.PreserveReference.RoofDirectoryData);
        }

        private async Task CreateTestFile(string home, string rootHash, string directoryHash, string fileHash)
        {
            var directory = await ExecuteCommand("CREATE_DIRECTORY", directoryHash, SerializeDirectory(home, "docs", rootHash));
            Check(directory is [_, var hash] && hash == directoryHash, "CREATE_DIRECTORY returned the wrong path hash.");

            var file = new RoofFileData
            {
                Name = "note.txt",
                Path = Path.Combine(home, "docs", "note.txt"),
                ParentDirectory = directoryHash
            };
            var context = RoofFileDataJSONContext.PreserveReference.RoofFileData;
            var created = await ExecuteCommand("CREATE_FILE", fileHash, JsonSerializer.Serialize(file, context));
            Check(created is [_, var createdHash] && createdHash == fileHash, "CREATE_FILE returned the wrong path hash.");

            file.Data = "roof"u8.ToArray();
            file.ShouldOverwriteData = true;
            await ExecuteCommand("UPDATE_FILE", fileHash, JsonSerializer.Serialize(file, context));

            file.Data = "!"u8.ToArray();
            file.ShouldOverwriteData = false;
            file.ShouldAppendData = true;
            await ExecuteCommand("UPDATE_FILE", fileHash, JsonSerializer.Serialize(file, context));
        }

        private async Task TestStorage(bool manageHost, bool registered)
        {
            // Fixed reference hashes catch changes to the absolute paths or hashing algorithm.
            string home = manageHost ? "/srv/roof/playground" : "/roof/playground";
            string rootHash = manageHost ? "dac6b5b67dc34910" : "c152d1b1b67adb6f";
            string directoryHash = manageHost ? "a85fd4f5e1cf0770" : "c1f9f10de08590d5";
            string fileHash = manageHost ? "6418ec97df75010f" : "d05151bbd6467f5b";

            var root = await ExecuteCommand("GET_BASE_DIRECTORY");
            var current = JsonSerializer.Deserialize(root[1], RoofDirectoryDataJSONContext.PreserveReference.RoofDirectoryData);
            Check(current?.Path == home && current.HashedPath == rootHash, "Unexpected Home path or hash.");

            if (!registered)
                await CreateTestFile(home, rootHash, directoryHash, fileHash);

            await ExecuteCommand("GET_DIRECTORY", directoryHash);
            var metadata = await ExecuteCommand("GET_FILE", fileHash);
            var saved = JsonSerializer.Deserialize(metadata[1], RoofFileDataJSONContext.PreserveReference.RoofFileData);
            Check(saved?.Path == Path.Combine(home, "docs", "note.txt") && saved.Size == 5,
                "GET_FILE did not return the expected five-byte note.txt.");
            var data = await ExecuteCommand("GET_FILE_DATA", fileHash);
            Check(data[^1] == "cm9vZiE=", "The saved note.txt contents changed.");

            await VerifyDirectoryCopy(home, rootHash, directoryHash);
        }

        private async Task VerifyDirectoryCopy(string home, string rootHash, string directoryHash)
        {
            string copy = Security.XxHash64.GenerateHashedPath(Path.Combine(home, "copy"));
            string renamed = Security.XxHash64.GenerateHashedPath(Path.Combine(home, "renamed"));
            await ExecuteCommand("CREATE_DIRECTORY", copy, SerializeDirectory(home, "copy", rootHash));
            await ExecuteCommand("COPY_DIRECTORY", directoryHash, copy);
            await ExecuteCommand("UPDATE_DIRECTORY", copy, SerializeDirectory(home, "renamed", rootHash));

            string child = Security.XxHash64.GenerateHashedPath(Path.Combine(home, "renamed", "docs", "note.txt"));
            var data = await ExecuteCommand("GET_FILE_DATA", child);
            Check(data[^1] == "cm9vZiE=", "The copied file was unreadable after the directory rename.");
            await ExecuteCommand("DELETE_FILE", child);
            await ExecuteCommand("DELETE_DIRECTORY", renamed);
        }
    }
}
