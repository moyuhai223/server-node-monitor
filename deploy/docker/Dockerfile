# syntax=docker/dockerfile:1
# Build context = repository root:  docker build -f deploy/docker/Dockerfile -t snm-master .

# ---- web assets ----
# web assets and framework-dependent IL are architecture neutral: build them natively on the build host (QEMU crashes node)
FROM --platform=$BUILDPLATFORM node:22-alpine AS web
RUN apk add --no-cache bash
WORKDIR /src
COPY web/admin/package.json web/admin/package-lock.json web/admin/
COPY web/sdk/package.json web/sdk/package-lock.json web/sdk/
COPY web/emerald-snm/package.json web/emerald-snm/pnpm-lock.yaml web/emerald-snm/
RUN corepack enable && corepack prepare pnpm@10.5.2 --activate
RUN cd web/admin && npm ci --no-audit --no-fund \
 && cd ../sdk && npm ci --no-audit --no-fund \
 && cd ../emerald-snm && pnpm install --frozen-lockfile --ignore-scripts
COPY web/ web/
COPY scripts/build-web.sh scripts/
RUN bash scripts/build-web.sh --out /out/wwwroot --skip-install

# ---- master build ----
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/SNM.Contracts/SNM.Contracts.csproj src/SNM.Contracts/
COPY src/SNM.Master/SNM.Master.csproj src/SNM.Master/
RUN dotnet restore src/SNM.Master/SNM.Master.csproj
COPY src/ src/
COPY deploy/install-agent.sh deploy/install-agent.ps1 deploy/restore-master.sh deploy/
COPY --from=web /out/wwwroot src/SNM.Master/wwwroot
ARG VERSION=1.0.0
RUN dotnet publish src/SNM.Master/SNM.Master.csproj -c Release -o /app --no-restore -p:Version="${VERSION#v}"

# ---- runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV SNM_LISTEN=http://0.0.0.0:5080 \
    SNM_DATA_DIR=/data \
    SNM_KNOWN_NETWORKS=172.16.0.0/12 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=0
RUN mkdir -p /data && chown $APP_UID:$APP_UID /data
VOLUME /data
EXPOSE 5080
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
  CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/5080 && printf 'GET /healthz HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -n1 <&3 | grep -q ' 200 '"]
USER $APP_UID
ENTRYPOINT ["dotnet", "snm-master.dll"]
