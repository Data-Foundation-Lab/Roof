using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Roof.Engine.Tools;
using Roof.Common.Tools;

//typedef std::string RoofClientID
using RoofClientID = string;

namespace Roof.Engine.Managers
{
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(RoofConfiguration))]
    public partial class RoofConfigurationJSONContext : JsonSerializerContext
    {
    }

    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(RoofClientConfig))]
    public partial class RoofClientConfigJSONContext : JsonSerializerContext
    {
    }

    public class RoofClientConfig
    {
        public int AccessCount { get; set; }
        public string OSSystemUsername { get; set; }
    }

    public partial class RoofConfiguration
    {
        ///////////RAW///////////
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Sha256FileHash { get; set; }
        ///////////RAW///////////

        ///////////ENCRYPTED///////////
        public bool ManageHost { get; set; }
        public int SchemaVersion { get; set; }
        public string RoofIdentifier { get; set; }
        public bool HasCompletedInitialSetup { get; set; }
        public Dictionary<RoofClientID, RoofClientConfig> RegisteredClients { get; set; }
        ///////////ENCRYPTED///////////
    }

    public class ConfigurationManager
    {
        internal const int CURRENT_CONFIG_FILE_SCHEMA_VERSION = 3;

        private const UnixFileMode PRIVATE_FILE_FILE_MODE = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        private const UnixFileMode PRIVATE_DIRECTORY_FILE_MODE = PRIVATE_FILE_FILE_MODE | UnixFileMode.UserExecute;

        internal static string InstallationRoot { get; } = Directory.GetCurrentDirectory();
        private static string _keyRoot = InstallationRoot;
        private static string KeyDirectory => SafePath.CanonicalizeUnder(Path.Combine(_keyRoot, "keys"), _keyRoot);
        private static string _configurationEncryptionKeyFilePath =>
            SafePath.CanonicalizeUnder(Path.Combine(KeyDirectory, "roof_config.key"), KeyDirectory);
        private static readonly string _configurationFileDirectory = Path.Combine(InstallationRoot, "roof_config");
        private static readonly string _configurationFilePath = Path.Combine(_configurationFileDirectory, "config.json");

        internal static string ClientKeyPath(string clientID)
        {
            if (!SecurityManager.IsValidClientID(clientID))
                throw new ArgumentException("Invalid client ID.");

            return SafePath.CanonicalizeUnder(Path.Combine(KeyDirectory, $"{clientID}.key"), KeyDirectory);
        }

        // Only successful bootstrap can grant host access. Concurrent and repeated callers
        // share one decision, independent of the mutable configuration and key location.
        private static readonly Lazy<Task<bool>> _bootstrap = new(InitializeCore);
        internal static bool HostManagementEnabled { get; private set; }

        // Keep ownership until process exit. Shutdown can time out while client work is still running.
        private static volatile InstallationOwnership? _installationOwnership;
        internal static bool IsInstallationOwner => _installationOwnership != null;

        private static RoofConfiguration _configuration = new();

        private static async Task WriteEncryptionKey(string path, string nek, string niv, bool overwrite)
        {
            byte[] keyBytes = Convert.FromBase64String(nek);
            byte[] ivBytes = Convert.FromBase64String(niv);
            if (keyBytes.Length != 32 || ivBytes.Length != 16)
                throw new ArgumentException("Encryption keys require a 32-byte key and a 16-byte IV.");

            var safeKeyDir = KeyDirectory;
            var safeKeyFile = SafePath.CanonicalizeUnder(path, safeKeyDir);
            Directory.CreateDirectory(safeKeyDir, PRIVATE_DIRECTORY_FILE_MODE);
            if (HostManagementEnabled)
            {
                string result = await Shell.ExecuteAsync(
                    $"sudo chown root:root -- {SafePath.ShellQuote(safeKeyDir)} && sudo chmod 700 -- {SafePath.ShellQuote(safeKeyDir)}");
                if (!string.IsNullOrEmpty(result))
                    throw new IOException("Failed to secure encryption key directory: " + result);
            }
            else
                File.SetUnixFileMode(safeKeyDir, PRIVATE_DIRECTORY_FILE_MODE);

            // Write privately, then replace atomically so failed rotation leaves the old key intact.
            string temporaryPath = safeKeyFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(temporaryPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = PRIVATE_FILE_FILE_MODE
                }))
                {
                    await stream.WriteAsync(keyBytes.Concat(ivBytes).ToArray());
                }

                if (HostManagementEnabled)
                {
                    string result = await Shell.ExecuteAsync(
                        $"sudo chown root:root -- {SafePath.ShellQuote(temporaryPath)} && sudo chmod 600 -- {SafePath.ShellQuote(temporaryPath)}");
                    if (!string.IsNullOrEmpty(result))
                        throw new IOException("Failed to secure encryption key file: " + result);
                }

                SafePath.CanonicalizeUnder(safeKeyFile, safeKeyDir);
                File.Move(temporaryPath, safeKeyFile, overwrite);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        private static async Task<bool> CreateConfigEncryptionKey()
        {
            try
            {
                var encryptionKey = Security.AES256.GenerateAESIVAndKey();
                await WriteEncryptionKey(_configurationEncryptionKeyFilePath, encryptionKey.Item2, encryptionKey.Item1, false);
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogExceptionToFile("[ConfigurationManager]: Failed to create configuration encryption key.", ex);
                return false;
            }
        }

        private static async Task<bool> CreateRoofClientNetworkEncryptionKey(string clientID, string nek, string niv)
        {
            var path = ClientKeyPath(clientID);
            if (File.Exists(path))
            {
                // A retry must not silently accept an unrelated or damaged existing key.
                var expected = Convert.FromBase64String(nek).Concat(Convert.FromBase64String(niv)).ToArray();
                var existing = await File.ReadAllBytesAsync(path);
                if (Convert.FromBase64String(nek).Length != 32 || Convert.FromBase64String(niv).Length != 16 ||
                    !existing.SequenceEqual(expected))
                    return false;
            }

            return await SaveRoofClientNetworkEncryptionKeyCore(clientID, nek, niv);
        }

        public static Task<bool> SaveRoofClientNetworkEncryptionKey(string clientID, string nek, string niv) =>
            IsInstallationOwner ? SaveRoofClientNetworkEncryptionKeyCore(clientID, nek, niv)
                : Task.FromResult(BlockOperation("Saving a client key requires installation ownership."));

        private static async Task<bool> SaveRoofClientNetworkEncryptionKeyCore(string clientID, string nek, string niv)
        {
            try
            {
                await WriteEncryptionKey(ClientKeyPath(clientID), nek, niv, true);
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogExceptionToFile("[ConfigurationManager]: Failed to save roof client network encryption key.", ex);
                return false;
            }
        }

        public static Task<bool> Initialize() => _bootstrap.Value;

        private static async Task<bool> InitializeCore()
        {
            var ownership = new InstallationOwnership();
            try
            {
                if (!ownership.TryAcquire(InstallationRoot))
                    return false;

                SafePath.CanonicalizeUnder(_configurationFilePath, InstallationRoot);
                Directory.CreateDirectory(_configurationFileDirectory);
                if (!ownership.TryAcquire(_configurationFileDirectory))
                    return false;

                bool existing = File.Exists(_configurationFilePath);
                if (existing && !File.Exists(_configurationEncryptionKeyFilePath))
                    _keyRoot = "/etc/Roof";
                if (!existing)
                    Directory.CreateDirectory(KeyDirectory, PRIVATE_DIRECTORY_FILE_MODE);

                // Even an unmanaged legacy configuration can use the appliance keys.
                if (!ownership.TryAcquire(KeyDirectory))
                    return false;

                if (existing)
                {
                    var contents = await File.ReadAllBytesAsync(_configurationFilePath);
                    if (await LoadConfiguration(contents, ownership) == null)
                        return false;
                }
                else
                {
                    if (!TryAcquirePlaygroundOwnership(ownership, false))
                        return false;
                    if (!File.Exists(_configurationEncryptionKeyFilePath) && !await CreateConfigEncryptionKey())
                        return false;
                    if (!await CreateDefaultConfigurationFile())
                        return false;
                }

                _installationOwnership = ownership;
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogExceptionToFile("[ConfigurationManager]: Initialisation failed.", ex);
                return false;
            }
            finally
            {
                // Bootstrap awaits every write and starts no workers. Only this failure
                // path can safely drop locks before process termination.
                if (!IsInstallationOwner)
                    ownership.Dispose();
            }
        }

        private static bool TryAcquirePlaygroundOwnership(InstallationOwnership ownership, bool manageHost)
        {
            var path = ClientFileSystemManager.GetPlaygroundPath(manageHost);
            if (!manageHost)
                Directory.CreateDirectory(path, PRIVATE_DIRECTORY_FILE_MODE);

            // The appliance key lock serializes first-time host provisioning. Never
            // create host paths before bootstrap has granted host management.
            return ownership.TryAcquire(path, allowMissing: manageHost);
        }

        internal static bool TryEnsureAppliancePlaygroundOwnership()
        {
            if (!HostManagementEnabled || _installationOwnership == null)
                return BlockOperation("Appliance ownership required.");

            try
            {
                var path = ClientFileSystemManager.PlaygroundPath;
                Directory.CreateDirectory(path);
                return _installationOwnership.TryAcquire(path);
            }
            catch (Exception ex)
            {
                Logger.LogExceptionToFile("[ConfigurationManager]: Failed to secure the appliance playground.", ex);
                return false;
            }
        }

        private static bool BlockOperation(string reason)
        {
            string message = $"[ConfigurationManager]: {reason}";
            Console.Error.WriteLine(message);
            Logger.LogToFile(message, LogSeverity.Danger);
            return false;
        }

        internal static Task<bool> SaveLoadedConfiguration()
        {
            return IsInstallationOwner ? SaveConfiguration(_configuration) : Task.FromResult(true);
        }

        public static RoofConfiguration GetConfiguration() => _configuration;

        public static Task<bool> SaveConfiguration(RoofConfiguration? configuration) =>
            IsInstallationOwner ? SaveConfigurationCore(configuration, HostManagementEnabled)
                : Task.FromResult(BlockOperation("Saving configuration requires installation ownership."));

        private static async Task<bool> SaveConfigurationCore(RoofConfiguration? configuration, bool manageHost)
        {
            try
            {
                if (configuration == null)
                {
                    Logger.LogToFile("[ConfigurationManager] - SaveConfiguration(): Manager is not initialized properly.", LogSeverity.Danger);
                    return false;
                }

                // A runtime edit must not silently grant privileges on the next restart either.
                var snapshot = new RoofConfiguration()
                {
                    ManageHost = manageHost,
                    SchemaVersion = configuration.SchemaVersion,
                    RoofIdentifier = configuration.RoofIdentifier,
                    HasCompletedInitialSetup = configuration.HasCompletedInitialSetup,
                    RegisteredClients = configuration.RegisteredClients
                };
                snapshot.Sha256FileHash = ComputeConfigurationIntegrityHash(snapshot);

                //Serialise
                string serialisedJsonConfig = JsonSerializer.Serialize(
                    snapshot,
                    RoofConfigurationJSONContext.Default.RoofConfiguration
                );

                if (!File.Exists(_configurationEncryptionKeyFilePath))
                {
                    Logger.LogToFile("[ConfigurationManager] - SaveConfiguration(): Failed to find config encryption key.", LogSeverity.Danger);
                    return false;
                }
                
                var readConfigEncryptionKeyContent = await File.ReadAllBytesAsync(_configurationEncryptionKeyFilePath);
                
                if (readConfigEncryptionKeyContent.Length != 48)
                {
                    Logger.LogToFile("[ConfigurationManager] - SaveConfiguration(): Config encryption key file is invalid.", LogSeverity.Danger);
                    return false;
                }
                
                byte[] readCfgEncKey = readConfigEncryptionKeyContent.Take(32).ToArray();  // AES-256 = 32 bytes
                byte[] readCfgEncIV = readConfigEncryptionKeyContent.Skip(32).Take(16).ToArray(); // AES block size = 16 bytes

                string loadedCfgEncKey = Convert.ToBase64String(readCfgEncKey);
                string loadedCfgEncIV = Convert.ToBase64String(readCfgEncIV);
                
                byte[] encryptedConfig = Security.AES256.ManagedNetworkEncrypt(loadedCfgEncKey, loadedCfgEncIV, serialisedJsonConfig);
                
                string temporaryPath = _configurationFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporaryPath, encryptedConfig);
                    File.Move(temporaryPath, _configurationFilePath, true);
                }
                finally
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                }
                configuration.Sha256FileHash = snapshot.Sha256FileHash;
                _configuration = configuration;
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogToFile($"[ConfigurationManager] - SaveConfiguration(): Exception occurred while trying to save configuration. Exception: {ex.Message}", LogSeverity.Danger);
                return false;
            }
        }

        private static async Task<RoofConfiguration?> LoadConfiguration(byte[] readEncryptedConfigFileContent, InstallationOwnership ownership)
        {
            try
            {
                if (!File.Exists(_configurationEncryptionKeyFilePath))
                {
                    Logger.LogToFile("[ConfigurationManager] - LoadConfiguration(): Failed to find config encryption key.", LogSeverity.Danger);
                    return null;
                }
                
                var readConfigEncryptionKeyContent = await File.ReadAllBytesAsync(_configurationEncryptionKeyFilePath);
                
                if (readConfigEncryptionKeyContent.Length != 48)
                {
                    Logger.LogToFile("[ConfigurationManager] - LoadConfiguration(): Config encryption key file is invalid.", LogSeverity.Danger);
                    return null;
                }
                
                byte[] readCfgEncKey = readConfigEncryptionKeyContent.Take(32).ToArray();  // AES-256 = 32 bytes
                byte[] readCfgEncIV = readConfigEncryptionKeyContent.Skip(32).Take(16).ToArray(); // AES block size = 16 bytes

                string loadedCfgEncKey = Convert.ToBase64String(readCfgEncKey);
                string loadedCfgEncIV = Convert.ToBase64String(readCfgEncIV);
                
                string configFileContent = Security.AES256.ManagedNetworkDecrypt(loadedCfgEncKey, loadedCfgEncIV, readEncryptedConfigFileContent, readEncryptedConfigFileContent.Length);

                if (!configFileContent.IsStringJson())
                {
                    Logger.LogToFile("[ConfigurationManager] -  LoadConfiguration(): Failed to decrypt config file.", LogSeverity.Danger);
                    return null;
                }
                
                RoofConfiguration? deserialisedConfig = JsonSerializer.Deserialize<RoofConfiguration>(configFileContent, RoofConfigurationJSONContext.Default.RoofConfiguration);

                if(deserialisedConfig == null)
                {
                    Logger.LogToFile($"[ConfigurationManager] - LoadConfiguration(): deserialisedConfig returned null.");
                    return null;
                }
                
                //Compute runtime hash and check...
                string? originalHash = deserialisedConfig.Sha256FileHash;
                if (string.IsNullOrWhiteSpace(originalHash))
                {
                    Logger.LogToFile("[ConfigurationManager] - LoadConfiguration(): Missing stored config integrity hash.", LogSeverity.Danger);
                    return null;
                }
                
                string computedRuntimeHash = deserialisedConfig.SchemaVersion < CURRENT_CONFIG_FILE_SCHEMA_VERSION
                    ? ComputeLegacyConfigurationIntegrityHash(configFileContent)
                    : ComputeConfigurationIntegrityHash(deserialisedConfig);
                if (!computedRuntimeHash.Equals(originalHash))
                {
                    Logger.LogToFile($"[ConfigurationManager] - LoadConfiguration(): A mismatch has been detected between the runtime hash and the stored hash. Startup blocked. Manual recovery required. No replacement config was generated.", LogSeverity.Danger);
                    return null;
                }
                
                bool manageHost = deserialisedConfig.ManageHost;
                if (manageHost && _keyRoot != "/etc/Roof")
                {
                    BlockOperation("Managed installations require the appliance key store.");
                    return null;
                }

                if (!TryAcquirePlaygroundOwnership(ownership, manageHost))
                    return null;

                if (deserialisedConfig.SchemaVersion < CURRENT_CONFIG_FILE_SCHEMA_VERSION)
                {
                    if (deserialisedConfig.SchemaVersion < 2)
                        deserialisedConfig = await Migrate(configFileContent, deserialisedConfig);
                    deserialisedConfig.SchemaVersion = CURRENT_CONFIG_FILE_SCHEMA_VERSION;

                    // After migration, persist upgraded file
                    if (!await SaveConfigurationCore(deserialisedConfig, manageHost))
                        return null;
                }
                
                HostManagementEnabled = manageHost;
                _configuration = deserialisedConfig;
                return _configuration;
            }
            catch (Exception ex)
            {
                Logger.LogExceptionToFile("[ConfigurationManager]: Failed to load configuration.", ex);
                return null;
            }
        }

        private static async Task<bool> CreateDefaultConfigurationFile()
        {
            try
            {
                var defaultConfig = new RoofConfiguration()
                {
                    ///////////ENCRYPTED///////////
                    ManageHost = false,
                    SchemaVersion = CURRENT_CONFIG_FILE_SCHEMA_VERSION,
                    RoofIdentifier = Guid.NewGuid().ToString().Replace("-", ""),
                    HasCompletedInitialSetup = false,
                    RegisteredClients = new Dictionary<RoofClientID, RoofClientConfig>()
                    ///////////ENCRYPTED///////////
                };

                return await SaveConfigurationCore(defaultConfig, false);
            }
            catch (Exception ex)
            {
                Logger.LogExceptionToFile($"[ConfigurationManager] - CreateDefaultConfigurationFile(): Exception occurred while trying to create default configuration.", ex);
                return false;
            }
        }
        
        private static async Task<RoofConfiguration> Migrate(string rawJson, RoofConfiguration current)
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            
            //ROOT LEVEL MIGRATIONS
            Logger.LogToFile("[ConfigurationManager] - Migrate(): Migrating root-level configurations...");
            //ROOT LEVEL MIGRATIONS END

            //CHILDREN LEVEL MIGRATIONS
            Logger.LogToFile("[ConfigurationManager] - Migrate(): Migrating children-level configurations...");
            if (root.TryGetProperty("RegisteredClients", out var clientsEl) &&
                clientsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var clientProp in clientsEl.EnumerateObject())
                {
                    var clientId = clientProp.Name;
                    var clientObj = clientProp.Value;

                    if (current.RegisteredClients == null)
                        current.RegisteredClients = new Dictionary<RoofClientID, RoofClientConfig>();

                    if (!current.RegisteredClients.TryGetValue(clientId, out var clientCfg) || clientCfg == null)
                    {
                        clientCfg = new RoofClientConfig();
                        current.RegisteredClients[clientId] = clientCfg;
                    }

                    // OLD -> NEW mappings
                    if (clientObj.TryGetProperty("NetworkEncryptionKey", out var oldNEK) &&
                        oldNEK.ValueKind == JsonValueKind.String &&
                        clientObj.TryGetProperty("NetworkEncryptionIV", out var oldNIV) &&
                        oldNIV.ValueKind == JsonValueKind.String)
                    {
                        bool createRfCliNEKStatus = await CreateRoofClientNetworkEncryptionKey(clientId, oldNEK.GetString()!, oldNIV.GetString()!);
                        
                        if(!createRfCliNEKStatus)
                            throw new IOException($"Failed to migrate roof client network encryption key for {clientId}.");
                    }
                    else
                    {
                        if (clientObj.TryGetProperty("NetworkEncryptionKey", out _) ||
                            clientObj.TryGetProperty("NetworkEncryptionIV", out _))
                            throw new IOException($"Invalid legacy encryption key for {clientId}.");

                        var keyContent = await File.ReadAllBytesAsync(ClientKeyPath(clientId));
                        if (keyContent.Length != 48 || !await SaveRoofClientNetworkEncryptionKeyCore(clientId,
                                Convert.ToBase64String(keyContent.Take(32).ToArray()),
                                Convert.ToBase64String(keyContent.Skip(32).ToArray())))
                            throw new IOException($"Invalid encryption key for {clientId}.");
                    }
                }
            }

            Logger.LogToFile("[ConfigurationManager] - Migrate(): Migration complete.");
            return current;
        }
        
        private static string ComputeLegacyConfigurationIntegrityHash(string rawJson)
        {
            // Older schemas included client keys in their serialized integrity hash.
            var config = JsonNode.Parse(rawJson)!.AsObject();
            config.Remove("Sha256FileHash");
            return Security.SHA256.ComputeSha256Hash(config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }

        private static string ComputeConfigurationIntegrityHash(RoofConfiguration config)
        {
            //Store the hash value field context
            string? existingHash = config.Sha256FileHash;

            //Exclude the hash value field from serialisation and hash check
            config.Sha256FileHash = null;

            //Generate at-runtime serialised config 
            string canonicalJson = JsonSerializer.Serialize(
                config,
                RoofConfigurationJSONContext.Default.RoofConfiguration
            );

            //Restore original hash value context
            config.Sha256FileHash = existingHash;

            //Compute runtime hash
            return Security.SHA256.ComputeSha256Hash(canonicalJson);
        }

        // Lock stable directories, never files replaced by atomic saves or entries in client storage.
        private sealed class InstallationOwnership : IDisposable
        {
            private const int O_CLOEXEC = 0x80000;
            private const int LOCK_EX = 2;
            private const int LOCK_NB = 4;
            private const int ENOENT = 2;
            private const int EWOULDBLOCK = 11;

            private readonly Dictionary<string, SafeFileHandle> _directories = new();

            [DllImport("libc", SetLastError = true)]
            private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

            [DllImport("libc", SetLastError = true)]
            private static extern int flock(SafeFileHandle fd, int operation);

            internal bool TryAcquire(string directory, bool allowMissing = false)
            {
                if (!OperatingSystem.IsLinux())
                    return BlockOperation("Installation ownership requires Linux flock.");

                var path = SafePath.CanonicalizeUnder(directory, directory);
                if (_directories.ContainsKey(path))
                    return true;

                // The trailing /. requires a directory even on architectures with different O_DIRECTORY values.
                int fd = open(Path.Combine(path, "."), O_CLOEXEC);
                if (fd < 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (allowMissing && error == ENOENT)
                        return true;

                    return BlockOperation($"Cannot open installation directory {path} (errno {error}).");
                }

                var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                if (flock(handle, LOCK_EX | LOCK_NB) != 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    handle.Dispose();
                    return BlockOperation(error == EWOULDBLOCK
                        ? $"Installation already owned by another process: {path}."
                        : $"Cannot lock installation directory {path} (errno {error}).");
                }

                _directories.Add(path, handle);
                return true;
            }

            public void Dispose()
            {
                foreach (var handle in _directories.Values)
                    handle.Dispose();
            }
        }
    }
}
