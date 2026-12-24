# Build from the repository root: docker build -f src/VendorPortal/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props ./
COPY src/VendorPortal src/VendorPortal
RUN dotnet publish src/VendorPortal -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# curl is used by the Compose health check.
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "VendorPortal.dll"]
