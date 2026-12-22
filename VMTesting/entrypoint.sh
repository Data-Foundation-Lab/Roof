#!/bin/bash
set -eu

if [[ ${1:-} != --test ]]; then
    exec "$@"
fi

fail() {
    echo "Engine test failed. $*" >&2
    exit 1
}

# Only the wrappers' dedicated test volumes may be used here.
[[ $PWD == /roof && ${ROOF_VM_TEST:-} == 1 ]] || fail "Use the VMTesting run command."
console=/client/Roof.ClientTestConsole
engine=/engine/Roof.Engine
[[ -x $console && -x $engine ]] || fail "Compile Engine and ClientTestConsole for this architecture first."

pid=
cleanup() {
    if [[ -n $pid ]]; then
        kill -TERM "$pid" 2>/dev/null || true
        timeout 10 tail --pid="$pid" -f /dev/null || kill -KILL "$pid" 2>/dev/null || true
        wait "$pid" || true
    fi
    if [[ -d keys.saved && ! -e keys ]]; then
        mv keys.saved keys
    fi
}
trap cleanup EXIT
trap 'exit 1' INT TERM

verify_engine_log() {
    local line=0 next marker
    local markers=(
        "ManageHost=$1"
        'ClientManagerService initialized'
        'PathFinderService initialized'
        'UpdateService initialized'
        'ResourceManagerService initialized'
        'Engine startup completed'
        'Successfully terminated UpdateService'
        'Successfully terminated ResourceManagerService'
        'Successfully terminated ClientManagerService'
        'Successfully terminated PathFinderService'
        'Engine shutdown completed'
    )
    for marker in "${markers[@]}"; do
        next=$(grep -nFm1 "$marker" /tmp/roof.log | cut -d: -f1)
        [[ $next -gt $line ]] || fail "Missing or out of order: $marker"
        line=$next
    done
    grep -Fq 'Failed to decrypt client command packet' /tmp/roof.log || fail "Missing wrong-key rejection."
    grep -Fq 'The command packet was invalid' /tmp/roof.log || fail "Missing client ID rejection."
}

reject_contender() {
    local result=0
    timeout -k 2 10 "$engine" >/tmp/roof-contender.log 2>&1 || result=$?
    [[ $result == 1 ]] && grep -Fq "Installation already owned by another process: $1." /tmp/roof-contender.log ||
        fail "Expected ownership rejection for $1."
    if grep -Fq '[Exception Info]' /tmp/roof-contender.log; then
        fail "Lock contention was treated as an exception."
    fi
}

installation_snapshot() {
    find roof_config "$1" "$2" -printf '%p %i %m %T@\n' | sort
    find roof_config "$1" "$2" -type f -exec sha256sum {} + | sort
}

verify_ownership() {
    local keys=keys storage=playground directory before
    [[ -d keys ]] || keys=/etc/Roof/keys
    [[ $1 == False ]] || storage=/srv/roof/playground
    before=$(installation_snapshot "$keys" "$storage")
    reject_contender /roof
    for directory in roof_config "$keys" "$storage"; do
        local result=0
        flock -n -E 75 "$directory" true || result=$?
        [[ $result == 75 ]] || fail "Expected a busy ownership lock for $directory."
    done
    if [[ $keys == /etc/Roof/keys ]]; then
        # A different working directory must still contend for appliance keys.
        (cd "$(mktemp -d)" && cp -r /roof/roof_config . && reject_contender "$keys")
    fi
    [[ $(installation_snapshot "$keys" "$storage") == "$before" ]] || fail "Contender modified installation state."
}

reject_bootstrap() {
    local result=0
    timeout -k 2 10 "$engine" >failed.log 2>&1 || result=$?
    [[ $result == 1 ]] || fail "Expected bootstrap rejection in $PWD, got $result."
    ! grep -q 'ManageHost=' failed.log || fail "Failed bootstrap selected a runtime mode."
}

verify_incomplete_installations() (
    cd "$(mktemp -d)"
    mkdir roof_config keys playground
    local path
    for path in roof_config/.config.json.tmp keys/old.key playground/data /srv/roof/playground/appliance-only; do
        echo untouched >"$path"
        reject_bootstrap
        [[ $(cat "$path") == untouched && ! -e roof_config/config.json && ! -e keys/roof_config.key ]] ||
            fail "Replaced installation state with $path present."
        mv "$path" saved
    done

    # Force a failure between key publication and configuration publication.
    chmod 500 roof_config
    reject_bootstrap
    chmod 700 roof_config
    [[ ! -e roof_config/config.json && $(stat -c %s keys/roof_config.key) == 48 ]] ||
        fail "Expected a preserved installation key after configuration write failure."
    cp keys/roof_config.key saved-key
    reject_bootstrap
    cmp saved-key keys/roof_config.key && [[ ! -e roof_config/config.json ]] ||
        fail "Retried incomplete installation without explicit recovery."
    echo "PASS installation remnants and interrupted initialization"
)

verify_local_key_rejection() (
    cd "$(mktemp -d)"
    reject_bootstrap
    [[ ! -e roof_config/config.json && ! -e keys/roof_config.key ]] ||
        fail "Ignored existing appliance keys."
    cp -r /roof/roof_config .
    mkdir keys
    local key=keys/roof_config.key length
    for length in 0 47 48 49; do
        truncate -s "$length" "$key"
        reject_bootstrap
        [[ $(stat -c %s "$key") == "$length" ]] || fail "Replaced malformed key."
    done
    cp /etc/Roof/keys/roof_config.key "$key"
    chmod 000 "$key"
    reject_bootstrap
    chmod 600 "$key"
    chmod 000 keys
    reject_bootstrap
    chmod 700 keys
    chmod 000 roof_config/config.json
    reject_bootstrap
    chmod 600 roof_config/config.json
    cmp "$key" /etc/Roof/keys/roof_config.key
    cmp roof_config/config.json /roof/roof_config/config.json
    mv "$key" saved-key
    mkfifo "$key"
    reject_bootstrap
    echo "PASS invalid and inaccessible local files with valid appliance keys"
)

verify_ownership_lifecycle() (
    # Use only disposable copies for failure injection and forced termination.
    cd "$(mktemp -d)"
    exec 9<.
    flock -n 9
    reject_contender "$PWD"
    [[ ! -e roof_config && ! -e keys && ! -e playground ]] || fail "Contender created installation state."
    exec 9<&-

    # An unexpected path error must be logged and block startup before any write.
    (
        cd "$(mktemp -d)"
        mkdir target
        ln -s target roof_config
        reject_bootstrap
        [[ ! -e target/config.json && ! -e keys && ! -e playground ]] ||
            fail "Unsafe configuration path did not block startup."
        grep -Fq 'Symbolic links are not permitted' Logs/*.log || fail "Missing path error diagnostic."
    )

    cp -r /roof/roof_config /roof/keys .
    mkdir playground
    local directory writer attempt
    for directory in roof_config keys playground; do
        exec 9<"$directory"
        flock -n 9
        reject_contender "$PWD/$directory"
        exec 9<&-
    done

    mv roof_config/config.json saved
    echo corrupt >roof_config/config.json
    reject_bootstrap
    [[ $(cat roof_config/config.json) == corrupt ]] || fail "Bad configuration was accepted or replaced."
    mv saved roof_config/config.json

    # Block a real request in its client key read. Hold the final save open too
    # so that ownership can be checked after the bounded client drain times out.
    local client_key=keys/0123456789abcdef0123456789abcdef.key
    mv "$client_key" saved-client-key
    mkfifo "$client_key"
    "$engine" >owner.log 2>&1 &
    pid=$!
    trap 'kill -KILL "$pid" 2>/dev/null || true' EXIT
    timeout 15 grep -m1 'Listening for local TCP clients' < <(tail -n +1 -F --pid="$pid" owner.log) >/dev/null ||
        fail "Engine failed to restart after failed bootstrap."
    mv keys/roof_config.key saved-config-key
    mkfifo keys/roof_config.key
    exec 7<>/dev/tcp/127.0.0.1/8671
    # An 11-byte ManagedTCP frame triggers client key lookup before decryption.
    printf '\0\0\0\013MTCP_DATA:x' >&7
    # Opening the write end succeeds only once the engine opens the read end.
    (exec 8>"$client_key"; touch reading; exec sleep 60) &
    writer=$!
    trap 'kill -KILL "$pid" "$writer" 2>/dev/null || true' EXIT
    for attempt in {1..100}; do
        [[ ! -e reading ]] || break
        sleep .05
    done
    [[ -e reading ]] || fail "Client request did not start."
    kill -TERM "$pid"
    reject_contender "$PWD"
    timeout 30 grep -m1 'Failed to finish active client requests' < <(tail -n +1 -F --pid="$pid" owner.log) >/dev/null ||
        fail "Client request did not outlive the shutdown timeout."
    reject_contender "$PWD"
    kill -KILL "$pid"
    wait "$pid" 2>/dev/null || [[ $? == 137 ]]
    kill "$writer" 2>/dev/null || true
    trap - EXIT
    for directory in . roof_config keys playground; do
        flock -n "$directory" true || fail "Lock survived termination for $directory."
    done
    echo "PASS installation ownership, failed startup, shutdown timeout and SIGKILL"
)

run_engine() {
    local expected_mode=${1:-False} identity
    if [[ $expected_mode == False ]]; then
        # Catch even unsuccessful probes when administrative binaries are absent.
        printf '%s\n' 'echo unexpected >>/tmp/roof-shell-attempts' 'exit 1' >/tmp/roof-no-shell
        BASH_ENV=/tmp/roof-no-shell "$engine" >/tmp/roof.log 2>&1 &
    else
        "$engine" >/tmp/roof.log 2>&1 &
    fi
    pid=$!
    timeout 90 "$console" --test
    verify_ownership "$expected_mode"
    if [[ $expected_mode == False && -d keys.saved ]]; then
        # Cross the 15-second AP monitoring tick during the appliance-key run.
        sleep 16
    fi
    kill -TERM "$pid"
    timeout 65 tail --pid="$pid" -f /dev/null || fail "Shutdown exceeded 65 seconds."
    wait "$pid" || fail "Engine exited with status $?."
    pid=

    [[ ! -e /tmp/roof-shell-attempts ]] || fail "Independent engine invoked Bash."
    verify_engine_log "$expected_mode"
    "$console" --test saved
    identity=$(cut -d' ' -f1 /tmp/roof-expected)
    [[ ${first_identity:-$identity} == "$identity" ]] || fail "Installation ID changed."
    first_identity=$identity
}

key_digest() (
    cd "$1" || exit 1
    [[ $(stat -c %a .) == 700 ]] || fail "Expected mode 0700 on the key directory."
    for file in *.key; do
        [[ $(stat -c %a "$file") == 600 ]] || fail "Expected mode 0600 on each key."
    done
    sha256sum *.key
)

prepare_managed_installation() {
    # The existing full runtime boots systemd. The engine configures the SSH service.
    local attempt
    for attempt in {1..30}; do
        [[ -S /run/systemd/private ]] && break
        sleep 1
    done
    [[ -S /run/systemd/private ]] || fail "systemd did not start within 30 seconds."
    groupadd -f roofsftpusers
    usermod -aG roofsftpusers roof
    chown root:root /home/roof
    chmod 755 /home/roof
    systemctl start ssh

    if [[ ! -e roof_config/config.json ]]; then
        run_engine
        "$console" --test managed
        mv keys /etc/Roof/
        mv playground /srv/roof/
    fi
}

verify_managed_storage() {
    local dir acl entry settings
    [[ $(stat -c %U:%G:%a /srv/roof) == root:root:755 ]] || fail "Unexpected chroot owner or mode."
    for dir in /srv/roof/playground{,/docs}; do
        [[ $(stat -c %U:%G:%a "$dir") == root:roofsftpusers:2770 ]] || fail "Unexpected owner or mode for $dir."
        acl=$(getfacl -cp "$dir")
        for entry in user::rwx group::rwx mask::rwx other::---; do
            grep -Fxq "default:$entry" <<< "$acl" || fail "Missing default ACL $entry on $dir."
        done
    done

    systemctl is-active --quiet ssh || fail "SSH is inactive."
    sshd -t
    settings=$(sshd -T -C user=roof,host=localhost,addr=127.0.0.1)
    grep -Fxq 'chrootdirectory /srv/roof' <<< "$settings" || fail "Unexpected SSH chroot."
    grep -Fxq 'forcecommand internal-sftp -d /playground -u 0007' <<< "$settings" || fail "Unexpected SFTP command."
    runuser -u roof -- test -w /srv/roof/playground/docs/note.txt || fail "The roof user cannot write note.txt."
}

if [[ ${2:-} == arm64 ]]; then
    prepare_managed_installation
    before=$(key_digest /etc/Roof/keys)
    run_engine True
    run_engine True
    [[ $(key_digest /etc/Roof/keys) == "$before" ]] || fail "Appliance keys changed."
    verify_managed_storage
    echo "PASS managed restart, key persistence, SSH and ACLs"
else
    [[ $EUID != 0 ]] || fail "Expected an unprivileged user."
    if [[ -d keys.saved && ! -e keys ]]; then
        mv keys.saved keys
    fi
    mkdir /srv/roof/playground
    verify_incomplete_installations
    run_engine
    verify_ownership_lifecycle
    before=$(key_digest keys)
    run_engine
    [[ $(key_digest keys) == "$before" ]] || fail "Local keys changed."

    # Keep the original keys on the volume while testing the fallback on tmpfs.
    cp -a keys /etc/Roof/
    verify_local_key_rejection
    echo untouched >/srv/roof/playground/appliance-only
    mv keys keys.saved
    run_engine
    [[ ! -e keys && $(key_digest /etc/Roof/keys) == "$before" ]] || fail "Appliance key fallback changed the keys."
    [[ $(cat /srv/roof/playground/appliance-only) == untouched && ! -e /srv/roof/playground/docs ]] ||
        fail "Independent storage used the appliance playground."
    echo "PASS independent restart and appliance key fallback"
fi
