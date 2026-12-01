# 網站（Cloud Run）。建置：docker build -t allmoneyback-web .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props AllMoneyBack.sln ./
COPY src/ src/
RUN dotnet publish src/AllMoneyBack.Web/AllMoneyBack.Web.csproj -c Release -o /app --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_ENVIRONMENT=Production \
    PORT=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "AllMoneyBack.Web.dll"]
