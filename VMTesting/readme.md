# Roof engine and Client Compilation and Testing Guide

Both wrappers use Docker. Run the commands from `VMTesting/` with Docker configured for Linux containers and native execution or emulation of the target CPU. On Windows replace `./roof-vm.sh` with `roof-vm.bat`. Use one runtime at a time because both publish TCP 8671 and UDP 6969.

| Target | Architecture argument | Runtime | Persistent state |
| --- | --- | --- | --- |
| Independent Linux x64 | Default, `amd64` or `x64` | Ordinary user, foreground engine, loopback ports | Docker volume `roof-engine-amd64` |
| Raspberry Pi 5 environment | `arm64` | Privileged ARM64 Debian, optional systemd | Original engine artefact directory mounted at `/roof` |

### Independent Linux x64

```sh
./roof-vm.sh build-compile
./roof-vm.sh compile-engine
./roof-vm.sh build-runtime
./roof-vm.sh run-engine
```

Docker uses `linux/amd64` and .NET uses `linux-x64`. The compiler publishes NativeAOT output under `Src/VM_PUBLISHED_ARTIFACTS/linux-x64/Roof.Engine/`. The runtime mounts that directory read-only at `/engine`. The working directory `/roof` is writable by the image's app user. There is no sudo, SSH port, systemd or privileged container. The default Docker network permits outbound access. Use Debug for local testing because other configurations enable update checks with known ARM64 assumptions.

On first start expect `ManageHost=False`. From the Docker host use a local client at `127.0.0.1:8671` and send `ROOF_PRESENCE_BEAM` to UDP `127.0.0.1:6969` for `ROOF_PRESENCE_BEAM_ALIVE`. Register a synthetic client and write a playground file. Stop with Ctrl+C or `docker stop -t 60 roof-runtime-amd64`. Repeat `run-engine` and reconnect with the saved client key to check the file and installation identity. Rebuilding the executable leaves `keys/`, `roof_config/`, `playground/` and `Logs/` in the named volume. For a fresh installation, only if all test data can be discarded, stop the container and remove that volume with `docker volume rm roof-engine-amd64`.

All dual-platform commands default to AMD64. Append `arm64` to each build and run command for Raspberry Pi 5. `compile-clienttestconsole` publishes alongside the x64 engine in its own project directory. `compile-pf` and `run-engine-full` are ARM64-only and still select ARM64 when called without an argument.

#### Troubleshooting AMD64 on Apple Silicon

If `compile-engine` reports `exec /bin/bash: exec format error`, test the compiler image without mounting the source tree.

```sh
docker run --rm --platform linux/amd64 --entrypoint /bin/bash roof-compile-amd64 -c 'uname -m'
```

Expect `x86_64`. If the same error occurs, check AMD64 emulation in Docker Desktop. Once other containers can safely stop, restart Docker Desktop and repeat the check. If it succeeds, retry `./roof-vm.sh compile-engine`. Selecting `arm64` changes the output to a Raspberry Pi build.

If this happens after stopping an older privileged Pi container, rebuild the Pi image with `./roof-vm.sh build-runtime arm64`. The updated image masks systemd's binfmt service and automount so the guest leaves Docker's binary format handlers alone.

### Raspberry Pi 5 precautions

Run the Pi runtime actions only inside a disposable test VM with isolated networking. They launch privileged containers with writable host mounts. The runtime image uses public test passwords, allows root SSH login and publishes SSH and Roof ports on the Docker host. Keep production state, credentials and networks outside this environment. See [privileged development and test execution](../DEVELOPMENT.md#83-privileged-development-and-test-execution).

## Table of Contents

1. [Prerequisites](#prerequisites)
2. [Setting Up the Compilation Environment](#setting-up-the-compilation-environment)
   - [Installing Docker](#installing-docker)
   - [Compiling Roof engine for ARM64 Linux](#compiling-roof-engine-for-arm64-linux)
   - [Compiling Roof Client on Native Platforms](#compiling-roof-client-on-native-platforms)
   - [Independent Linux x64](#independent-linux-x64)
3. [Running Roof engine in the Testing Environment](#running-roof-engine-in-the-testing-environment)
   - [Setting Up the Runtime Environment](#setting-up-the-runtime-environment)
   - [Testing the Roof engine](#testing-the-roof-engine)
4. [Shutdown Instructions](#shutdown-instructions)
5. [engine regression testing](#engine-regression-testing)
6. [Compatibility record](#roofengine-compatibility-record)
7. [API consumers](#manager-and-service-consumers)
8. [Known limitations](#existing-defects-and-verification-limits)

---

## Prerequisites

Before proceeding, ensure you have the following prerequisites installed on your system:

- **Docker**: Docker is required to build and run the Docker containers used for compilation and testing.
- **Virtual Machine or Host Environment**: The steps outlined here are intended to be run on a virtual machine or in a dedicated testing environment. The following Pi commands require Linux ARM64 support.

---

## Setting Up the Compilation Environment

### Installing Docker

To install Docker, follow the official installation instructions for your operating system, which can be found at https://www.docker.com/get-started/.

Verify that Docker is installed and running:

```bash
docker version
```

### Compiling Roof engine for ARM64 Linux

1. **Navigate to the VM Testing Directory**

   ```bash
   cd VMTesting
   ```

2. **Build the Docker Image for ARM64 Compilation**

   Execute the following command to build the Docker image tailored for ARM64 Linux compilation:

   ```bash
   WINDOWS: roof-vm.bat build-compile arm64
   UNIX: ./roof-vm.sh build-compile arm64
   ```

3. **Run the Docker Container for Automatic ARM64 Compilation**

   Launch the Docker container with the following command:

   ```bash
   WINDOWS: roof-vm.bat compile-engine arm64
   UNIX: ./roof-vm.sh compile-engine arm64
   ```

The engine output is `Src/Roof.Engine/VM_PUBLISHED_ARTIFACTS/`, relative to the repository root. `compile-engine-ia arm64`, `compile-engine-beta arm64` and `compile-engine-release arm64` select the other configurations and share that output directory.

### Compiling Roof Client on Native Platforms

To compile Roof Client, install the .NET 10 SDK from https://dotnet.microsoft.com/en-us/download/dotnet/10.0.

After installation:

1.  **Navigate to the Roof.Client project directory.**
2.  **Build the managed Roof Client library:**

    ```bash
    dotnet build Roof.Client.csproj -c DEBUG
    ```

    Use the project file explicitly: the nested solution only declares Debug and Release, while the project also declares IA and Beta. No runtime identifier is required.

3.  **Verify that the library has been successfully built:**
    ```text
    Src/Roof.Client/bin/DEBUG/net10.0/Roof.Client.dll
    ```

    This path is relative to the repository root; `Roof.Common.dll` is alongside it. The existing project does not define a native `.so` or `.dylib` export workflow.

## Running Roof engine in the Testing Environment

The following commands select the Pi image. The image alone does not enable managed mode. A fresh configuration defaults to independent mode even on ARM64. Managed operation needs an existing encrypted configuration with `ManageHost=true`, its matching keys at `/etc/Roof/keys` and storage at `/srv/roof/playground`. The original Pi wrapper only persists `/roof`. Container-local appliance paths disappear on removal.

### Setting Up the Runtime Environment

1. **Navigate to the VM Testing Directory**

   ```bash
   cd VMTesting
   ```

2. **Build the Docker Image for the Runtime Environment**

   Execute the following command to build the Docker image for the runtime environment:

   ```bash
   WINDOWS: roof-vm.bat build-runtime arm64
   UNIX: ./roof-vm.sh build-runtime arm64
   ```

### Testing the Roof engine

1. **Run the Roof engine**

   Execute the following command to start the Roof engine:

   ```bash
   WINDOWS: roof-vm.bat run-engine arm64
   UNIX: ./roof-vm.sh run-engine arm64
   ```

   To use the runtime image's default systemd command, execute the following command:

   ```bash
   WINDOWS: roof-vm.bat run-engine-full arm64
   UNIX: ./roof-vm.sh run-engine-full arm64
   ```

2. **Shutdown or Leave the Terminal Open**

   When finished, follow the [shutdown instructions](#shutdown-instructions) below. Ordinary `run-engine` overrides the systemd command with a shell, so systemd service operations can fail; `run-engine-full` requires working systemd/cgroup support.

   If you plan to continue using the container, you can leave the terminal open for later use.

   > **Note:** `Src/Roof.Engine/VM_PUBLISHED_ARTIFACTS/` is mounted at `/roof`. Files and state written there persist on the host. Rebuilding updates the mounted files but does not restart an already running process.

---

## Shutdown Instructions

Compilation containers exit and remove themselves when publishing finishes. For ARM64 `run-engine`, stop the engine and exit the remaining Bash shell.

Exiting the `run-engine-full` interactive shell leaves its detached container running. Stop it from the host:

```bash
docker stop roof-runtimeVM
```

The wrapper uses `--rm`, so the stopped container is removed; mounted artefacts remain on the host.

## engine regression testing

Use the existing Debug engine and Roof.ClientTestConsole builds. The optional `--test` flag runs the console against the engine on container loopback. The ordinary run commands are unchanged. Run from VMTesting. On Windows substitute `roof-vm.bat` for `./roof-vm.sh`.

Both test workflows launch a second engine while the first owns the installation. They require exit code 1 and an ownership diagnostic, compare configuration, key and playground contents and metadata, and check the directory locks with Linux `flock`. With appliance keys, a contender in another working directory must also fail. The next boot checks release after SIGTERM. Rebuild the runtime image to include changes to `entrypoint.sh`.

### Linux x64

```sh
./roof-vm.sh build-compile
./roof-vm.sh build-runtime
./roof-vm.sh compile-engine
./roof-vm.sh compile-clienttestconsole
./roof-vm.sh run-engine --test
```

The first run uses an empty `roof-test-amd64` volume. The engine generates the installation and the console registers a client and writes a file. The second boot reuses the installation. For the third boot the entrypoint copies the same keys to a temporary /etc/Roof/keys and moves the local directory aside. It restores the original keys on exit. Later runs reuse the same client and data. The ordinary roof-engine-amd64 volume is untouched.

The x64 test also uses a disposable copy under `/tmp` for contention before first boot, failed configuration loading, and forced termination. Named pipes hold a client key read and the final configuration save open. A second engine must still be rejected after the client shutdown timeout. The test checks that SIGKILL releases every lock. These checks do not exercise network filesystems or other hosts.

### Raspberry Pi 5

Use the existing disposable ARM64 systemd environment with its privileged execution precautions. The test publishes no ports. It needs real systemd and cgroup support. Always rebuild the runtime with ACL tools before the first test.

```sh
./roof-vm.sh build-compile arm64
./roof-vm.sh build-runtime arm64
./roof-vm.sh compile-engine arm64
./roof-vm.sh compile-clienttestconsole arm64
./roof-vm.sh run-engine-full arm64 --test
```

On first use, the engine creates an independent installation inside the Pi container. After enrolment and shutdown the console sets ManageHost and the existing roof username in the synthetic configuration, recomputes its hash and re-encrypts it. The entrypoint moves the keys and playground to the appliance paths, then runs two managed boots. Subsequent runs reuse the managed installation. The test uses systemd, OpenSSH and the image's roof account. It does not validate physical hardware, WLAN, AP setup or SFTP transfers.

### Repeat after a change

1. Record the commit and the synthetic ID and count printed after each successful shutdown. Require a zero exit code and the final PASS line. A clean x64 run should report counts 2, 3 and 4 with one ID. A clean Pi run should switch from ManageHost=False to True for the second and third boots.
2. Keep the test volumes. Recompile the changed components and rerun the same command. Confirm that the ID stays fixed, the count increases by one per connection and the existing file is still readable. The script compares key bytes by digest during each run. Record failures before resetting anything. Keep Debug logs and raw keys private.
3. To repeat first use, remove only the stopped test installation you intend to discard. This permanently deletes its synthetic records, keys and files.

```sh
docker volume rm roof-test-amd64
docker volume rm roof-test-arm64 roof-test-arm64-keys roof-test-arm64-storage
```

## Roof.Engine compatibility record

Reference source `d10b053`. The observations below use the Debug NativeAOT executable, synthetic clients and isolated Docker volumes. See the run commands above and the limitations below.

| Docker test on 17 December 2026 | Synthetic installation ID | Observed saved access counts |
| --- | --- | --- |
| Independent AMD64 | b5133d84a933472293427dd760d5515e | 2, 3, 4 on first use. 5 through 10 on two repeats |
| Raspberry Pi 5 ARM64 image | f86f8b24eeb540e38d6b183c1ff0ea05 | 2 before conversion, 3 and 4 in managed mode, 5 and 6 after container recreation |

Both runs used the Bash wrapper on Docker Desktop. Expect different IDs on new installations. The final AMD64 run passed immediately after the managed container stopped.

### Installation identity and schema

The working directory is /roof. ConfigurationManager reads /roof/roof_config/config.json as Base64 text. Decoding yields AES-256-CBC ciphertext with PKCS7 padding over the entire UTF-8 JSON object. The file has no plaintext mode selector. The configuration key file is roof_config.key. Client filenames are their 32-character hexadecimal IDs followed by .key. Each file holds 32 raw key bytes followed by a 16-byte IV. The key directory is 0700 and files 0600. The independent app user owns the independent test keys, including the accessible retained appliance store. Root owns managed keys.

| Installation | Key directory | ManageHost | Home | Client username |
| --- | --- | --- | --- | --- |
| fresh | /roof/keys | false | /roof/playground | null after enrolment |
| existing | /roof/keys | false | /roof/playground | null |
| retained-keys | /etc/Roof/keys | false | /roof/playground | null |
| managed | /etc/Roof/keys | true | /srv/roof/playground | roof |

A new installation generates a 32-digit lowercase GUID without separators. The following example shows the exact integrity input for a fresh installation using an example synthetic ID. It has two-space indentation, LF line endings and no trailing newline.

```json
{
  "ManageHost": false,
  "SchemaVersion": 3,
  "RoofIdentifier": "b5133d84a933472293427dd760d5515e",
  "HasCompletedInitialSetup": false,
  "RegisteredClients": {}
}
```

The stored object's first property is Sha256FileHash, the lowercase SHA-256 hex digest of those UTF-8 bytes. Serialisation excludes the null hash for hashing, restores the field, serialises again and encrypts. Client dictionary entries retain insertion order. Each value writes AccessCount followed by OSSystemUsername, including explicit nulls. The engine writes a temporary file and replaces the destination.

Existing installs use the local configuration key first and fall back to /etc/Roof/keys only when it is absent. The chosen directory also supplies client keys. A malformed local key shadows a valid appliance key. Missing keys, malformed keys, bad ciphertext or a hash mismatch block startup with exit 1 and leave the original config intact. Managed mode requires the appliance store. The independent restart also tests lookup with the same keys at the appliance path.

A missing `roof_config/config.json` permits first boot only when `roof_config/`, both key stores and both playgrounds are absent or empty. Any entry, including a hidden temporary file, blocks initialization. Inaccessible paths also block startup. A failed first boot can leave a key without a configuration. Preserve the entire installation and restore a matching configuration and keys from backup before retrying. Restarting will not generate a replacement identity.

The independent VM test checks remnants, interrupted first boot, inaccessible files and invalid local keys alongside valid appliance keys. Schema 3 requires explicit ManageHost and HasCompletedInitialSetup fields. Older schemas default missing ManageHost to false. For schema versions below 3 the integrity input is the parsed original object with Sha256FileHash removed and indentation reapplied. Versions below 2 migrate inline NetworkEncryptionKey and NetworkEncryptionIV or validate existing client files. The accepted installation is saved as schema 3. These migrations are outside the current checks.

### Independent boundary checks

The Linux test wrapper sets `BASH_ENV` for independent engine runs to detect attempted Bash commands even when host tools are missing. It checks all eight disabled responses before CONNECT, including on restart with accessible appliance keys. A writable appliance playground stays separate from native storage. The fallback run spans the 15-second AP monitoring interval.

### Local client behaviour

UDP 6969 replies to ROOF_PRESENCE_BEAM with ROOF_PRESENCE_BEAM_ALIVE. TCP 8671 frames use a four-byte big-endian payload length. Data starts with `MTCP_DATA:` and heartbeats are `MTCP_HEARTBEAT`. Requests carry ClientID and Requests. Replies carry Status and Responses.

1. Send plaintext `TCP INFO REQUEST` with client ID `0123456789abcdef0123456789abcdef`. The successful response contains TCP_ENCRYPTION_INFO, the same ID, Base64 key and Base64 IV.
2. Encrypt `REGISTER REQUEST` using the issued material. Expect `RFCLIENT 0123456789abcdef0123456789abcdef REGISTER SUCCESS`. The matching key is saved, setup becomes complete and AccessCount starts at 1.
3. A wrong key or a mismatched ID produces no command reply. The logs distinguish decryption failure from an invalid command packet. A valid GET_ROOFID returns the installation identity even before CONNECT. A successful CONNECT returns only CONNECT_COMMAND_RESULT and increments the count. Shutdown persists it.
4. Reopen TCP after process restart and use the same key without enrolment. Retrieve the same file.

Independent mode rejects each of the following authenticated requests with the correct argument count. The exact response has Status false and two response strings. The first is in the table. The second is always `Host management is disabled.` including punctuation.

| Command and arguments | First response |
| --- | --- |
| CREATE_ROOF_USER username password | CREATE_ROOF_USER_COMMAND_RESULT |
| ROTATE_ROOTPASSWORD | ROTATE_ROOTPASSWORD_COMMAND_RESULT |
| ROTATE_CLIENTPASSWORD | ROTATE_CLIENTPASSWORD_COMMAND_RESULT |
| GET_WIFI_LIST | GET_WIFI_LIST_COMMAND_RESULT |
| CONNECT_TO_WIFI ssid password | CONNECT_TO_WIFI_COMMAND_RESULT |
| GET_CURRENT_WIFI | GET_CURRENT_WIFI_COMMAND_RESULT |
| FORGET_CURRENT_WIFI | FORGET_CURRENT_WIFI_COMMAND_RESULT |
| RESTART_ROOF | RESTART_ROOF_COMMAND_RESULT |

### Storage

Home is shared between clients. HashedPath is lowercase xxHash64 over the UTF-8 absolute path without a trailing slash. ParentDirectory refers to the parent hash. FileHash covers content independently. Relocating a tree changes its path hashes.

| Absolute path | HashedPath |
| --- | --- |
| /roof/playground | c152d1b1b67adb6f |
| /roof/playground/docs | c1f9f10de08590d5 |
| /roof/playground/docs/note.txt | d05151bbd6467f5b |
| /srv/roof/playground | dac6b5b67dc34910 |
| /srv/roof/playground/docs | a85fd4f5e1cf0770 |
| /srv/roof/playground/docs/note.txt | 6418ec97df75010f |

GET_BASE_DIRECTORY, GET_DIRECTORY and GET_FILE return serialised metadata. CREATE_DIRECTORY and CREATE_FILE return the new path hash. The client creates an empty file, overwrites it with `roof` and appends `!` using separate UPDATE_FILE calls with only the intended flag set. The result is five bytes. GET_FILE_DATA returns `cm9vZiE=` as the last response. COPY_DIRECTORY into a sibling followed by UPDATE_DIRECTORY to rename the sibling makes descendants accessible through their new hashes. DELETE_FILE removes the copied file and DELETE_DIRECTORY removes the remaining copied tree. The reference file in docs remains intact.

### Managed host expectations

| Object | Required or observed state |
| --- | --- |
| /srv/roof | root:root 0755, SSH chroot |
| /home/roof | Fixture account home root:root 0755, account belongs to roofsftpusers |
| Existing playground | Preserve owner, recursively assign roofsftpusers, grant group rwX, remove other access, set setgid on directories |
| Fixture tree | root:roofsftpusers, 2770 for directories and 0660 for existing note.txt |
| Default directory ACL | default:user::rwx, default:group::rwx, default:mask::rwx, default:other::--- |
| New native objects | root:roofsftpusers, 2770 for directories and 0770 for files |
| SSH Match Group roofsftpusers | ChrootDirectory /srv/roof and ForceCommand internal-sftp -d /playground -u 0007 |

The Pi entrypoint verifies effective sshd settings, default ACLs and write access as roof. Legacy migration from `/home/<username>/playground` and conflict suffixes `.migrated-<username>` are source observations. Independent startup skips migration.

### Lifecycle

Program registers cancellation handlers and loads configuration before security and device checks. Independent startup creates its local playground with 0700 on first use and skips host provisioning. Managed Debug checks OpenSSH, handles legacy storage, prepares the shared playground and restarts SSH.

ServiceManager initialises ClientManagerService, PathFinderService, UpdateService and ResourceManagerService in that order. It starts separate background threads. Completion order can vary. Both listener responses are required. The local client timer removes stale clients every 15 seconds and checks AP requirements only in managed mode.

SIGTERM cancels the main loop. ShutdownManager enters shutdown once, stops Update, Resource, Client and PathFinder in that order, drains tracked client work, saves loaded configuration and flushes output. The checks require successful termination markers in order and exit 0. Ctrl+C uses the same cancellation path by inspection.

## Manager and service consumers

Source audit of Roof.Engine at `d10b053`. The engine executable references Roof.Common. No other tracked production project directly references Roof.Engine. Roof.Client depends on the network protocol and shared DTOs. Roof.ClientTestConsole references Roof.Client and Roof.Common. Its VM test option uses the existing Roof.Client registration and command APIs. This inventory covers repository consumers. It cannot exclude callers from other repositories.

### Public managers

| API | Consumers and behaviour to preserve |
| --- | --- |
| ConfigurationManager.Initialize | Program loads installation before system checks. The manager also chooses the key root used by all later reads and writes |
| GetConfiguration | Program, ClientManagerService, PathFinderService, UpdateService, ClientManager, ClientManagementCommandHandlers, ClientFileSystemManager and RoofClient read the same mutable configuration |
| SaveConfiguration | Registration in ClientManager, account setup in ClientManagementCommandHandlers and internal creation, migration and shutdown save paths. CONNECT mutates the shared record before the eventual save |
| SaveRoofClientNetworkEncryptionKey | ClientManager registration, ClientManagementCommandHandlers encryption rotation and internal key migration. ClientManager and RoofClient read keys through internal ClientKeyPath |
| ClientManager.SetNetworkMessageProvider and SetRemoteNetworkMessageProvider | ClientManagerService installs local TCP transport. PathFinderService manages the remote transport |
| ClientManager connected-client operations | ClientManagerService uses endpoint lookup, add, removal and snapshots. PathFinderService uses remote lookup or creation, snapshots and removal. ClientManager also evicts duplicate and stale sessions |
| ClientManager registration and dispatch | ClientManagerService calls TryGetFirstTimeUnverifiedClientByEndpoint and both HandleFirstTimeClientTCP methods. ClientManager maintains the pending list. Local and remote services dispatch HandleClientCommandPacket. Both command-handler classes call SendMessageToClient. ClientManagerService schedules RemoveStaleClients |
| ClientFileSystemManager.PlaygroundPath, EnsureSharedPlayground, MigrateLegacyPlaygrounds | Program selects independent storage or prepares the appliance tree. |
| ClientFileSystemManager constructor | ClientManager during command validation and ClientManagementCommandHandlers during CONNECT and user creation. RoofClient stores the instance as FSManager |
| GetBaseDirectory, GetDirectory, CreateDirectory, UpdateDirectory, CopyDirectory, DeleteDirectory | FileSystemCommandHandlers, including repeated GetDirectory calls for GET_DIRECTORIES |
| GetFile, GetFileData, CreateFile, UpdateFile, DeleteFile | FileSystemCommandHandlers maps request arguments to manager calls and builds response packets |
| SecurityManager.PeformSecurityAndIntegrityCheck and DeviceManager.PerformDeviceCheck | Program calls both before provisioning. The spelling of PeformSecurityAndIntegrityCheck matches the existing API |
| SecurityManager validation helpers | ClientManagerService, ClientManager and ConfigurationManager validate IDs. ClientManagementCommandHandlers checks usernames, password and text inputs. ClientFileSystemManager and UpdateManager validate names. SafePath validates text |
| UpdateManager.CheckForUpdate | Program startup and periodic UpdateService in IA, Beta and Release |
| ReleaseServerIngressManager.GetLatestVersion, GetOfficialEngineHash, GetEngineDownloadInfo | UpdateManager obtains release metadata, hash and artefact location |

No active external call site was found within the repository for ClientManager.GetOrAddConnectedClient, ClientManager.HasConnectedClient or ClientFileSystemManager.CurrentWorkingDirectory. Check symbol references again before removal.

### Internal services and shared dependencies

ServiceBase and all concrete services are internal. ServiceManager constructs static singleton instances and invokes Initialize, Start and Terminate. Program calls InitializeServices and StartServices. ShutdownManager calls TerminateServices. GetService has no identified caller.

| Service | Important dependencies |
| --- | --- |
| ClientManagerService | TCP provider, UDP discovery, registration, stale session cleanup, SetupAPManager and ShutdownManager client work tracking |
| PathFinderService | WebSocket provider, installation ID, remote sessions, heartbeat and timeout tasks |
| UpdateService | Setup flag, periodic timer and UpdateManager |
| ResourceManagerService | SystemResourceManager log rotation and eviction |

Program also calls SetupAPManager in managed non-Debug startup. ShutdownManager owns the shared cancellation token, signal registration, failure observation, client work tracking and final save. ClientManagementCommandHandlers requests reboot through it. ConfigurationManager caches the working directory and selected installation. ClientManager owns shared transports, endpoint state and registration gate. ClientFileSystemManager shares the base directory, lookup dictionaries and filesystem semaphore across clients. The regression procedure starts new processes to avoid carrying those caches between boots.

Recheck after moving APIs with symbol references and the following searches from the repository root. Inspect instance calls through FSManager as well as static manager references. Exclude commented examples.

```sh
git grep -n 'Roof.Engine' -- 'Src/**/*.csproj' 'Src/**/*.cs'
git grep -nE '(Manager|FSManager|ServiceManager)\\.' -- Src/Roof.Engine
git grep -nE 'ServiceBase|InitializeServices|StartServices|TerminateServices' -- Src/Roof.Engine
```

## Existing defects and verification limits

The following limitations are separate from the success criteria above.

### engine and protocol

- Program can log startup completion before either asynchronous listener binds. A TCP bind failure can be logged while the process continues. Check the actual listeners.
- Local enrolment sends the new key and IV in plaintext. The existing codec reuses stored IVs, and the configuration digest is unkeyed. Debug logging can include packets. Restrict all testing to isolated synthetic data.
- Independent storage is shared under the process account. A registered ID does not imply per-client filesystem isolation. New native managed files receive execute bits. An existing ordinary text file can have different modes after provisioning.
- A command encrypted with a matching registered key can succeed before CONNECT. The tests record GET_ROOFID in that order. Do not assume a separate challenge is enforced.
- Security and device checks are logging stubs. Public PathFinder and release endpoints are placeholders. The updater still selects ARM64 artefacts. Elevated relaunch is restricted to managed installations.
- An unprivileged process cannot normally read root-owned 0700 appliance keys. The x64 test gives the app user access to a temporary copy of the synthetic store. It tests lookup and persistence. It supplies no migration or production permission policy.
