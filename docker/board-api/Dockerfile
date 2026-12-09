# Board API + built UI. Build context = repo root:
#   docker build -f docker/board-api/Dockerfile -t aiboard-api:local .
# Production only; no secrets in the image (see docker-compose.board.yml and docs/WebBoard.md).

FROM node:22-bookworm-slim AS web
WORKDIR /src/web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# vite.config.ts writes to ../lambda/src/TaskBoard.Api/wwwroot
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY lambda/src/TaskBoard.Api/TaskBoard.Api.csproj lambda/src/TaskBoard.Api/
COPY lambda/src/TaskBoard.Board/TaskBoard.Board.csproj lambda/src/TaskBoard.Board/
RUN dotnet restore lambda/src/TaskBoard.Api/TaskBoard.Api.csproj
COPY lambda/src/TaskBoard.Api/ lambda/src/TaskBoard.Api/
COPY lambda/src/TaskBoard.Board/ lambda/src/TaskBoard.Board/
COPY --from=web /src/lambda/src/TaskBoard.Api/wwwroot lambda/src/TaskBoard.Api/wwwroot
RUN dotnet publish lambda/src/TaskBoard.Api/TaskBoard.Api.csproj -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
# Workflows are pinned in the image so the live board does not follow whatever branch is checked out.
COPY workflow.steps.json workflow.classic.json /config/
USER $APP_UID
EXPOSE 8080
ENV ASPNETCORE_ENVIRONMENT=Production \
    Urls=http://0.0.0.0:8080 \
    WorkflowConfigPath=/config/workflow.steps.json \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
HEALTHCHECK --interval=5s --timeout=5s --start-period=10s --retries=12 \
    CMD ["bash","-c","exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /healthz HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -1 <&3 | grep -q ' 200 '"]
ENTRYPOINT ["dotnet", "aiboard-api.dll"]
