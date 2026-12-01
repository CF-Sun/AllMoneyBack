# 舊資料搬遷（Cloud Run Job，一次性）。在 repo 根目錄建置：
#   docker build -f tools/AllMoneyBack.Migrator/Dockerfile -t allmoneyback-migrator .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props AllMoneyBack.sln ./
COPY src/ src/
COPY tools/ tools/
RUN dotnet publish tools/AllMoneyBack.Migrator/AllMoneyBack.Migrator.csproj -c Release -o /app --no-self-contained

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet", "AllMoneyBack.Migrator.dll"]
