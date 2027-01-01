FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build-env
WORKDIR /app

COPY Directory.Packages.props NuGet.Config ./
COPY src/Shared/QimErp.Proxy.Shared/QimErp.Proxy.Shared.csproj src/Shared/QimErp.Proxy.Shared/
COPY src/Modules/Mobile/QimErp.Proxy.Mobile.Shared/QimErp.Proxy.Mobile.Shared.csproj src/Modules/Mobile/QimErp.Proxy.Mobile.Shared/
COPY src/Modules/Mobile/QimErp.Proxy.Mobile.WebApi/QimErp.Proxy.Mobile.WebApi.csproj src/Modules/Mobile/QimErp.Proxy.Mobile.WebApi/

RUN dotnet restore src/Modules/Mobile/QimErp.Proxy.Mobile.WebApi/QimErp.Proxy.Mobile.WebApi.csproj --source https://api.nuget.org/v3/index.json

COPY src/Shared/ src/Shared/
COPY src/Modules/Mobile/ src/Modules/Mobile/
RUN dotnet publish src/Modules/Mobile/QimErp.Proxy.Mobile.WebApi/QimErp.Proxy.Mobile.WebApi.csproj -c Release -o /app/publish /p:UseAppHost=false --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --chown=$APP_UID:$APP_UID --from=build-env /app/publish .
USER $APP_UID

HEALTHCHECK --interval=30s --timeout=5s --start-period=40s --retries=3 CMD curl -f http://localhost:8080/ready || exit 1

ENTRYPOINT ["dotnet", "QimErp.Proxy.Mobile.WebApi.dll"]
