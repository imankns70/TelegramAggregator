FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /source
COPY src/ src/
RUN dotnet publish src/TelegramAggregator.WebAPI/TelegramAggregator.WebAPI.csproj \
    -c Release -o /publish \
    && find /publish/.playwright/node -type f -name node -exec chmod a+x {} + \
    && rm -rf /root/.nuget/packages /source/src/TelegramAggregator.WebAPI/bin /source/src/TelegramAggregator.WebAPI/obj

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_CLI_HOME=/tmp \
    PLAYWRIGHT_BROWSERS_PATH=/ms-playwright

# Use the browser revision selected by the published Playwright package.
COPY --from=build /publish/.playwright /tmp/playwright
RUN /tmp/playwright/node/linux-*/node /tmp/playwright/package/cli.js install --with-deps --only-shell chromium \
    && chmod -R a+rX /ms-playwright \
    && rm -rf /tmp/playwright /var/lib/apt/lists/*

COPY --from=build /publish/ ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "TelegramAggregator.WebAPI.dll"]
