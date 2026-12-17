# Independent Linux x64 runtime. Docker initializes the state volume from /roof.
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble
RUN mkdir /roof && chown app:app /roof
USER app
WORKDIR /roof
ENTRYPOINT ["/engine/Roof.Engine"]
