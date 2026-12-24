# Build from the repository root: docker build -f src/Worker/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY global.json Directory.Build.props ./
COPY src/Data src/Data
COPY src/Worker src/Worker
# The Playwright driver comes out of its package executable by the owner only.
RUN dotnet publish src/Worker -c Release -o /app && chmod -R a+rX /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .
# The driver of the package installs its own version of Chromium, so the two always match.
# Only the headless browser: the image is a third of mcr.microsoft.com/playwright/dotnet.
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
RUN apt-get update \
    && apt-get install -y --no-install-recommends libatomic1 \
    && .playwright/node/*/node .playwright/package/cli.js install --with-deps --only-shell chromium \
    && rm -rf /var/lib/apt/lists/*
# Compose may run the worker as another user, see WORKER_USER in .env.example.
RUN mkdir -p /data traces && chmod 1777 /data traces
ENV HOME=/tmp Worker__StorageStatePath=/data/storage-state.json
USER $APP_UID
ENTRYPOINT ["dotnet", "Worker.dll"]
