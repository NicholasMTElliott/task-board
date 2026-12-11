# Model gateway (P3-b, D24): the only route from an agent container to Anthropic. Build context = repo root:
#   docker build -f docker/model-gw/Dockerfile -t aiboard-model-gw:local .
# Built by scripts/egress-proxy.ps1 (it passes SOURCE_HASH and POLICY_VERSION). No secrets in the image:
# the Claude token and the run-token key arrive as compose secrets under /run/secrets.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY lambda/src/TaskBoard.ModelGateway/TaskBoard.ModelGateway.csproj lambda/src/TaskBoard.ModelGateway/
COPY lambda/src/TaskBoard.RunTokens/TaskBoard.RunTokens.csproj lambda/src/TaskBoard.RunTokens/
RUN dotnet restore lambda/src/TaskBoard.ModelGateway/TaskBoard.ModelGateway.csproj
COPY lambda/src/TaskBoard.ModelGateway/ lambda/src/TaskBoard.ModelGateway/
COPY lambda/src/TaskBoard.RunTokens/ lambda/src/TaskBoard.RunTokens/
RUN dotnet publish lambda/src/TaskBoard.ModelGateway/TaskBoard.ModelGateway.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG SOURCE_HASH=unknown
ARG POLICY_VERSION=0
LABEL aiboard.source=$SOURCE_HASH \
      aiboard.policy-version=$POLICY_VERSION
WORKDIR /app
COPY --from=build /app ./
USER $APP_UID
EXPOSE 8080
# Production is forced here and again in compose: the upstream override only exists in Development.
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
HEALTHCHECK --interval=5s --timeout=5s --start-period=10s --retries=12 \
    CMD ["bash","-c","exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /healthz HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -1 <&3 | grep -q ' 200 '"]
ENTRYPOINT ["dotnet", "aiboard-model-gw.dll"]
