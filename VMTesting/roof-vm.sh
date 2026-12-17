#!/bin/bash
set -eu

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SRC_DIR="$(dirname "$SCRIPT_DIR")/Src"

usage() {
    echo "Usage: $0 ACTION [amd64|x64|arm64]"
    echo "  build-compile, compile-clienttestconsole (default amd64)"
    echo "  build-runtime, compile-engine[-ia|-beta|-release], run-engine (default amd64)"
    echo "  compile-pf, run-engine-full (Raspberry Pi 5 / arm64 only)"
    exit 1
}

[[ $# -ge 1 && $# -le 2 ]] || usage
action=$1
arch=${2:-amd64}
if [[ -z ${2:-} && ( $action == compile-pf || $action == run-engine-full ) ]]; then
    arch=arm64
fi
case "$arch" in
    arm64) rid=linux-arm64 ;;
    amd64|x64) arch=amd64; rid=linux-x64 ;;
    *) usage ;;
esac

publish() {
    local project=$1
    shift
    local output="$SRC_DIR/$project/VM_PUBLISHED_ARTIFACTS"
    if [[ $arch == amd64 ]]; then
        output="$SRC_DIR/VM_PUBLISHED_ARTIFACTS/linux-x64/$project"
    fi
    docker run --rm --platform "linux/$arch" \
        -v "$SRC_DIR:/hostSrc:ro" -v "$output:/VM_PUBLISHED_ARTIFACTS" \
        "roof-compile-$arch" "$project/$project.csproj" "$@" -r "$rid"
}

run_pi() {
    docker network inspect roof-vm-net >/dev/null 2>&1 ||
        docker network create --driver bridge --subnet=192.168.0.0/24 --gateway=192.168.0.1 roof-vm-net
    local options=(--platform linux/arm64 --privileged --rm --network roof-vm-net
        -p 8671:8671/tcp -p 22:22/tcp -p 6969:6969/udp -p 8671:8671/udp
        -v "$SRC_DIR/Roof.Engine/VM_PUBLISHED_ARTIFACTS:/roof")
    if [[ $action == run-engine-full ]]; then
        docker run "${options[@]}" -d --name roof-runtimeVM --ip 192.168.0.254 roof-runtime
        docker exec -it roof-runtimeVM /bin/bash -c "sudo ./Roof.Engine; exec /bin/bash"
    else
        docker run "${options[@]}" -it --ip 192.168.0.253 roof-runtime /bin/bash -c "sudo ./Roof.Engine; exec /bin/bash"
    fi
}

case "$action" in
    build-compile)
        docker build --platform "linux/$arch" -t "roof-compile-$arch" -f "$SCRIPT_DIR/compile_$arch.dockerfile" "$SCRIPT_DIR"
        ;;
    build-runtime)
        if [[ $arch == amd64 ]]; then
            docker build --platform linux/amd64 -t roof-runtime-amd64 -f "$SCRIPT_DIR/runtime_amd64.dockerfile" "$SCRIPT_DIR"
        else
            docker build --platform linux/arm64 -t roof-runtime -f "$SCRIPT_DIR/runtime.dockerfile" "$SCRIPT_DIR"
        fi
        ;;
    compile-engine) publish Roof.Engine -c DEBUG ;;
    compile-engine-ia) publish Roof.Engine -c IA ;;
    compile-engine-beta) publish Roof.Engine -c BETA ;;
    compile-engine-release) publish Roof.Engine -c RELEASE ;;
    compile-clienttestconsole)
        publish Roof.ClientTestConsole
        ;;
    compile-pf)
        [[ $arch == arm64 ]] || usage
        publish Roof.PathFinder
        ;;
    run-engine|run-engine-full)
        if [[ $arch == amd64 ]]; then
            [[ $action == run-engine ]] || usage
            docker run --rm --platform linux/amd64 --name roof-runtime-amd64 \
                --cap-drop ALL --security-opt no-new-privileges \
                -p 127.0.0.1:8671:8671/tcp -p 127.0.0.1:6969:6969/udp \
                --mount "type=bind,src=$SRC_DIR/VM_PUBLISHED_ARTIFACTS/linux-x64/Roof.Engine,dst=/engine,readonly" \
                -v roof-engine-amd64:/roof roof-runtime-amd64
        else
            run_pi
        fi
        ;;
    *) usage ;;
esac
