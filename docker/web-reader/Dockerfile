# Web reader (P3-3): the one place that fetches pages for the tool gateway. Build context = repo root:
#   docker build -f docker/web-reader/Dockerfile -t aiboard-web-reader:local .
# Built by scripts/egress-proxy.ps1 (it passes SOURCE_HASH and POLICY_VERSION). No secrets in the image: the header key
# arrives as a compose secret.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY lambda/src/TaskBoard.WebReader/TaskBoard.WebReader.csproj lambda/src/TaskBoard.WebReader/
COPY lambda/src/TaskBoard.RunTokens/TaskBoard.RunTokens.csproj lambda/src/TaskBoard.RunTokens/
RUN dotnet restore lambda/src/TaskBoard.WebReader/TaskBoard.WebReader.csproj
COPY lambda/src/TaskBoard.WebReader/ lambda/src/TaskBoard.WebReader/
COPY lambda/src/TaskBoard.RunTokens/ lambda/src/TaskBoard.RunTokens/
RUN dotnet publish lambda/src/TaskBoard.WebReader/TaskBoard.WebReader.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG SOURCE_HASH=unknown
ARG POLICY_VERSION=0
LABEL aiboard.source=$SOURCE_HASH \
      aiboard.policy-version=$POLICY_VERSION
WORKDIR /app
COPY --from=build /app ./
USER $APP_UID
# The listener is set in code: the tools network address (WebReader__ListenSubnet) and loopback for the healthcheck.
# No ASPNETCORE_URLS, so the reader never listens on the internet-facing network.
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
HEALTHCHECK --interval=5s --timeout=10s --start-period=10s --retries=12 \
    CMD ["bash","-c","exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /healthz HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -1 <&3 | grep -q ' 200 '"]
ENTRYPOINT ["dotnet", "aiboard-web-reader.dll"]
