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

        internal static string InstallationRoot { get; private set; } = string.Empty;
        private static string _configurationFilePath = string.Empty;
        private static string _keyDirectory = string.Empty;
        private static bool _usesApplianceKeys;
        private static Func<string, UnixFileMode, Task> _setKeyPermissions = SetPrivatePermissions;

        // Only successful bootstrap can grant host access. Concurrent and repeated callers
        // share one decision, independent of the mutable configuration and key location.
        private static readonly Lazy<Task<bool>> _bootstrap = new(InitializeCore);
        internal static bool HostManagementEnabled { get; private set; }

        // Keep ownership until process exit. Shutdown can time out while client work is still running.
        private static volatile InstallationOwnership? _installationOwnership;
        internal static bool IsInstallationOwner => _installationOwnership != null;

        private static RoofConfiguration _configuration = new();

        private static string ConfigurationKeyPath(string directory) =>
            SafePath.CanonicalizeUnder(Path.Combine(directory, "roof_config.key"), directory);

        private static string ClientKeyPath(string clientID)
        {
            if (!SecurityManager.IsValidClientID(clientID))
                throw new ArgumentException("Invalid client ID.", nameof(clientID));

            return SafePath.CanonicalizeUnder(Path.Combine(_keyDirectory, $"{clientID}.key"), _keyDirectory);
        }

        private static (string Directory, bool Appliance) ResolveKeyDirectory(bool existing)
        {
            var local = SafePath.CanonicalizeUnder(Path.Combine(InstallationRoot, "keys"), InstallationRoot);
            if (!existing)
            {
                Directory.CreateDirectory(local, PRIVATE_DIRECTORY_FILE_MODE);
                return (local, false);
            }

            // Probe both components so a non-directory parent or access error blocks fallback.
            try
            {
                if ((File.GetAttributes(local) & FileAttributes.Directory) == 0)
                    throw new IOException("Expected a directory for local keys.");
                File.GetAttributes(ConfigurationKeyPath(local));
                return (local, false);
            }
            catch (FileNotFoundException)
            {
                return (SafePath.CanonicalizeUnder("/etc/Roof/keys", "/etc/Roof"), true);
            }
        }

        private static async Task<byte[]?> ReadIfPresent(string path)
        {
            try
            {
                return await File.ReadAllBytesAsync(path);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
        }

        private static async Task<byte[]?> ReadKey(string path)
        {
            var bytes = await ReadIfPresent(path);
            if (bytes != null && bytes.Length != 48)
                throw new InvalidDataException("Expected a 48-byte encryption key file.");
            return bytes;
        }

        private static Task SetPrivatePermissions(string path, UnixFileMode mode)
        {
            File.SetUnixFileMode(path, mode);
            return Task.CompletedTask;
        }

        private static async Task SetAppliancePermissions(string path, UnixFileMode mode)
        {
            var quoted = SafePath.ShellQuote(path);
            var result = await Shell.ExecuteAsync(
                $"sudo chown root:root -- {quoted} && sudo chmod {Convert.ToString((int)mode, 8)} -- {quoted}");
            if (!string.IsNullOrEmpty(result))
                throw new IOException("Failed to secure appliance key storage: " + result);
        }

        private static async Task WriteEncryptionKey(string path, byte[] bytes, bool overwrite)
        {
            if (bytes.Length != 48)
                throw new ArgumentException("Expected a 48-byte encryption key file.", nameof(bytes));

            // The directory is already locked. Do not recreate it if it disappears.
            await _setKeyPermissions(_keyDirectory, PRIVATE_DIRECTORY_FILE_MODE);
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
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
                    await stream.WriteAsync(bytes);
                }

                await _setKeyPermissions(temporaryPath, PRIVATE_FILE_FILE_MODE);
                SafePath.CanonicalizeUnder(path, _keyDirectory);
                File.Move(temporaryPath, path, overwrite);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private static async Task WriteConfigurationFile(byte[] ciphertext)
        {
            var path = SafePath.CanonicalizeUnder(_configurationFilePath, InstallationRoot);
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporaryPath, ciphertext);
                File.Move(temporaryPath, SafePath.CanonicalizeUnder(path, InstallationRoot), true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private static byte[] EncodeKey(string key, string iv)
        {
            byte[] keyBytes = Convert.FromBase64String(key);
            byte[] ivBytes = Convert.FromBase64String(iv);
            if (keyBytes.Length != 32 || ivBytes.Length != 16)
                throw new ArgumentException("Encryption keys require a 32-byte key and a 16-byte IV.");

            return keyBytes.Concat(ivBytes).ToArray();
        }

        private static (string Key, string IV) DecodeKey(byte[] bytes) =>
            (Convert.ToBase64String(bytes, 0, 32), Convert.ToBase64String(bytes, 32, 16));

        private static async Task<(string Key, string IV)> ReadConfigurationKey()
        {
            var path = ConfigurationKeyPath(_keyDirectory);
            var bytes = await ReadKey(path);
            if (bytes == null)
                throw new FileNotFoundException("Missing configuration key.");

            return DecodeKey(bytes);
        }

        internal static async Task<(string Key, string IV)?> ReadClientKey(string clientID)
        {
            if (!IsInstallationOwner)
                return null;
            var bytes = await ReadKey(ClientKeyPath(clientID));
            return bytes == null ? null : DecodeKey(bytes);
        }

        internal static void DeleteClientKey(string clientID)
        {
            if (!IsInstallationOwner)
                throw new InvalidOperationException("Deleting a client key requires installation ownership.");
            File.Delete(ClientKeyPath(clientID));
        }

        public static async Task<bool> SaveRoofClientNetworkEncryptionKey(string clientID, string nek, string niv)
        {
            if (!IsInstallationOwner)
                return BlockOperation("Saving a client key requires installation ownership.");

            try
            {
                await WriteEncryptionKey(ClientKeyPath(clientID), EncodeKey(nek, niv), true);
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
                InstallationRoot = Directory.GetCurrentDirectory();
                if (!ownership.TryAcquire(InstallationRoot))
                    return false;

                var configDirectory = SafePath.CanonicalizeUnder(Path.Combine(InstallationRoot, "roof_config"), InstallationRoot);
                Directory.CreateDirectory(configDirectory);
                if (!ownership.TryAcquire(configDirectory))
                    return false;

                _configurationFilePath = SafePath.CanonicalizeUnder(Path.Combine(configDirectory, "config.json"), configDirectory);
                var contents = await ReadIfPresent(_configurationFilePath);
                (_keyDirectory, _usesApplianceKeys) = ResolveKeyDirectory(contents != null);
                if (!ownership.TryAcquire(_keyDirectory))
                    return false;

                if (contents != null)
                {
                    if (await LoadConfiguration(contents, ownership) == null)
                        return false;
                }
                else
                {
                    if (!TryAcquirePlaygroundOwnership(ownership, false))
                        return false;
                    if (await ReadKey(ConfigurationKeyPath(_keyDirectory)) == null)
                    {
                        var (iv, key) = Security.AES256.GenerateAESIVAndKey();
                        await WriteEncryptionKey(ConfigurationKeyPath(_keyDirectory), EncodeKey(key, iv), false);
                    }
                    if (!await CreateDefaultConfigurationFile())
                        return false;
                }

                if (HostManagementEnabled)
                    _setKeyPermissions = SetAppliancePermissions;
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

                var (loadedCfgEncKey, loadedCfgEncIV) = await ReadConfigurationKey();
                byte[] encryptedConfig = Security.AES256.ManagedNetworkEncrypt(loadedCfgEncKey, loadedCfgEncIV, serialisedJsonConfig);
                
                await WriteConfigurationFile(encryptedConfig);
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
                var (loadedCfgEncKey, loadedCfgEncIV) = await ReadConfigurationKey();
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
                if (manageHost && !_usesApplianceKeys)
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

                    var existing = await ReadKey(ClientKeyPath(clientId));
                    byte[] bytes;
                    if (clientObj.TryGetProperty("NetworkEncryptionKey", out var oldNEK) &&
                        oldNEK.ValueKind == JsonValueKind.String &&
                        clientObj.TryGetProperty("NetworkEncryptionIV", out var oldNIV) &&
                        oldNIV.ValueKind == JsonValueKind.String)
                    {
                        bytes = EncodeKey(oldNEK.GetString()!, oldNIV.GetString()!);
                        if (existing != null && !existing.SequenceEqual(bytes))
                            throw new IOException($"Conflicting encryption key for {clientId}.");
                    }
                    else
                    {
                        if (clientObj.TryGetProperty("NetworkEncryptionKey", out _) ||
                            clientObj.TryGetProperty("NetworkEncryptionIV", out _) || existing == null)
                            throw new IOException($"Invalid legacy encryption key for {clientId}.");
                        bytes = existing;
                    }

                    // Migration runs before host access is granted, even on an appliance.
                    await WriteEncryptionKey(ClientKeyPath(clientId), bytes, true);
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
