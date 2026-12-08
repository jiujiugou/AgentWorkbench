# syntax=docker/dockerfile:1

# ---------- Stage 1: build frontend ----------
FROM node:22-bookworm-slim AS web
WORKDIR /web
COPY web/package*.json ./
RUN npm ci
COPY web/ ./
RUN npm run build

# ---------- Stage 2: build backend ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Directory.Build.props 与 global.json 必须一起进来：
# · Directory.Build.props 定义 ImplicitUsings / Nullable / 分析器级别——少了它，凡是用隐式 using
#   的源文件（CancellationToken、Task、Console……）全部编译失败，而这些文件在仓内是能编译的。
# · global.json 钉 SDK 版本，缺了它镜像里的 SDK 可能比本地新一个大版本。
COPY Directory.Build.props global.json ./
COPY src/ src/
RUN dotnet publish src/Host/AgentWorkbench.Webapi/AgentWorkbench.Webapi.csproj \
    -c Release -o /app/publish /p:UseAppHost=false

# ---------- Stage 3: runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
COPY --from=build /app/publish ./
COPY --from=web /web/dist ./wwwroot
ENTRYPOINT ["dotnet", "AgentWorkbench.Webapi.dll"]
