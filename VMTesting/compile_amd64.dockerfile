FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build

RUN apt-get update && apt-get install -y --no-install-recommends clang llvm zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*

ENV DOTNET_NOLOGO=true
WORKDIR /src

# Publish restores only the selected project and its dependencies for the supplied RID.
ENTRYPOINT ["/bin/bash", "-ec", "tar -C /hostSrc --exclude=bin --exclude=obj --exclude=VM_PUBLISHED_ARTIFACTS -cf - . | tar -xf -; exec dotnet publish \"$@\" -o /VM_PUBLISHED_ARTIFACTS", "--"]
