# gateway image (E12.4). Build context: identity-edge/gateway/
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Gateway.slnx ./
COPY src/Gateway.Api/Gateway.Api.csproj src/Gateway.Api/
# the solution also lists the test project, which is not part of the image: restore only the service
RUN dotnet restore src/Gateway.Api/Gateway.Api.csproj
COPY src/ src/
RUN dotnet publish src/Gateway.Api/Gateway.Api.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
# the base image ships an unprivileged user `app` (uid 1654); nothing secret is in the image, everything comes from the environment
USER 1654
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
# no curl in the image: the application answers its own health check (/healthz: the gateway is alive, whatever its backends do)
HEALTHCHECK --interval=15s --timeout=5s --start-period=10s --retries=3 CMD ["dotnet", "Gateway.Api.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Gateway.Api.dll"]
