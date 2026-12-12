# Tool gateway (P3-3): MCP tools for agent containers (web_search, web_fetch, echo). Build context = repo root:
#   docker build -f docker/tool-gw/Dockerfile -t aiboard-tool-gw:local .
# Built by scripts/egress-proxy.ps1 (it passes SOURCE_HASH and POLICY_VERSION). No secrets in the image: the tool-token
# key and the reader key arrive as compose secrets under /run/secrets.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY lambda/src/TaskBoard.ToolGateway/TaskBoard.ToolGateway.csproj lambda/src/TaskBoard.ToolGateway/
COPY lambda/src/TaskBoard.RunTokens/TaskBoard.RunTokens.csproj lambda/src/TaskBoard.RunTokens/
RUN dotnet restore lambda/src/TaskBoard.ToolGateway/TaskBoard.ToolGateway.csproj
COPY lambda/src/TaskBoard.ToolGateway/ lambda/src/TaskBoard.ToolGateway/
COPY lambda/src/TaskBoard.RunTokens/ lambda/src/TaskBoard.RunTokens/
RUN dotnet publish lambda/src/TaskBoard.ToolGateway/TaskBoard.ToolGateway.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG SOURCE_HASH=unknown
ARG POLICY_VERSION=0
LABEL aiboard.source=$SOURCE_HASH \
      aiboard.policy-version=$POLICY_VERSION
WORKDIR /app
COPY --from=build /app ./
# The call log volume mounts here. A new named volume copies the owner and mode of this folder, so the non-root user can write.
RUN mkdir -p /var/log/aiboard-tools && chown $APP_UID:$APP_UID /var/log/aiboard-tools && chmod 0700 /var/log/aiboard-tools
USER $APP_UID
EXPOSE 8080
# Production is forced here and again in compose.
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
HEALTHCHECK --interval=5s --timeout=10s --start-period=10s --retries=12 \
    CMD ["bash","-c","exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /healthz HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -1 <&3 | grep -q ' 200 '"]
# `docker exec aiboard-tool-gw /app/aiboard-tool-gw seed|export ...` is the worker's side door (see Cli.cs).
ENTRYPOINT ["dotnet", "aiboard-tool-gw.dll"]
