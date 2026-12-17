# Roof Engine and Client Compilation and Testing Guide

Both wrappers use Docker. Run the commands from `VMTesting/` with Docker configured for Linux containers and native execution or emulation of the target CPU. On Windows replace `./roof-vm.sh` with `roof-vm.bat`. Use one runtime at a time because both publish TCP 8671 and UDP 6969.

| Target | Architecture argument | Runtime | Persistent state |
| --- | --- | --- | --- |
| Independent Linux x64 | Default, `amd64` or `x64` | Ordinary user, foreground Engine, loopback ports | Docker volume `roof-engine-amd64` |
| Raspberry Pi 5 environment | `arm64` | Privileged ARM64 Debian, optional systemd | Original Engine artifact directory mounted at `/roof` |

### Independent Linux x64

```sh
./roof-vm.sh build-compile
./roof-vm.sh compile-engine
./roof-vm.sh build-runtime
./roof-vm.sh run-engine
```

Docker uses `linux/amd64` and .NET uses `linux-x64`. The compiler publishes NativeAOT output under `Src/VM_PUBLISHED_ARTIFACTS/linux-x64/Roof.Engine/`. The runtime mounts that directory read-only at `/engine`. The working directory `/roof` is writable by the image's app user. There is no sudo, SSH port, systemd or privileged container. The default Docker network permits outbound access. Use Debug for local testing because other configurations enable update checks with known ARM64 assumptions.

On first start expect `ManageHost=False`. From the Docker host use a local client at `127.0.0.1:8671` and send `ROOF_PRESENCE_BEAM` to UDP `127.0.0.1:6969` for `ROOF_PRESENCE_BEAM_ALIVE`. Register a synthetic client and write a playground file. Stop with Ctrl+C or `docker stop -t 60 roof-runtime-amd64`. Repeat `run-engine` and reconnect with the saved client key to check the file and installation identity. Rebuilding the executable leaves `keys/`, `roof_config/`, `playground/` and `Logs/` in the named volume. For a fresh installation, only if all test data can be discarded, stop the container and remove that volume with `docker volume rm roof-engine-amd64`.

All dual-platform commands default to AMD64. Append `arm64` to each build and run command for Raspberry Pi 5. `compile-clienttestconsole` publishes alongside the x64 Engine in its own project directory. `compile-pf` and `run-engine-full` are ARM64-only and still select ARM64 when called without an argument.

#### Troubleshooting AMD64 on Apple Silicon

If `compile-engine` reports `exec /bin/bash: exec format error`, test the compiler image without mounting the source tree.

```sh
docker run --rm --platform linux/amd64 --entrypoint /bin/bash roof-compile-amd64 -c 'uname -m'
```

Expect `x86_64`. If the same error occurs, check AMD64 emulation in Docker Desktop. Once other containers can safely stop, restart Docker Desktop and repeat the check. If it succeeds, retry `./roof-vm.sh compile-engine`. Selecting `arm64` changes the output to a Raspberry Pi build.

### Raspberry Pi 5 precautions

Run the Pi runtime actions only inside a disposable test VM with isolated networking. They launch privileged containers with writable host mounts. The runtime image uses public test passwords, allows root SSH login and publishes SSH and Roof ports on the Docker host. Keep production state, credentials and networks outside this environment. See [privileged development and test execution](../DEVELOPMENT.md#83-privileged-development-and-test-execution).

## Table of Contents

1. [Prerequisites](#prerequisites)
2. [Setting Up the Compilation Environment](#setting-up-the-compilation-environment)
   - [Installing Docker](#installing-docker)
   - [Compiling Roof Engine for ARM64 Linux](#compiling-roof-engine-for-arm64-linux)
   - [Compiling Roof Client on Native Platforms](#compiling-roof-client-on-native-platforms)
   - [Independent Linux x64](#independent-linux-x64)
3. [Running Roof Engine in the Testing Environment](#running-roof-engine-in-the-testing-environment)
   - [Setting Up the Runtime Environment](#setting-up-the-runtime-environment)
   - [Testing the Roof Engine](#testing-the-roof-engine)
4. [Shutdown Instructions](#shutdown-instructions)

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

### Compiling Roof Engine for ARM64 Linux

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

The Engine output is `Src/Roof.Engine/VM_PUBLISHED_ARTIFACTS/`, relative to the repository root. `compile-engine-ia arm64`, `compile-engine-beta arm64` and `compile-engine-release arm64` select the other configurations and share that output directory.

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

## Running Roof Engine in the Testing Environment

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

### Testing the Roof Engine

1. **Run the Roof Engine**

   Execute the following command to start the Roof Engine:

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

Compilation containers exit and remove themselves when publishing finishes. For ARM64 `run-engine`, stop Engine and exit the remaining Bash shell.

Exiting the `run-engine-full` interactive shell leaves its detached container running. Stop it from the host:

```bash
docker stop roof-runtimeVM
```

The wrapper uses `--rm`, so the stopped container is removed; mounted artifacts remain on the host.
