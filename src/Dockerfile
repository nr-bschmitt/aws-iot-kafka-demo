# One Dockerfile for all three .NET services:
#   docker build -f src/Dockerfile --build-arg PROJECT=DeviceSimulator src
ARG PROJECT

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src

COPY Directory.Build.props ./
COPY Shared/Shared.csproj Shared/
COPY ${PROJECT}/${PROJECT}.csproj ${PROJECT}/
RUN dotnet restore ${PROJECT}/${PROJECT}.csproj

COPY Shared/ Shared/
COPY ${PROJECT}/ ${PROJECT}/
RUN dotnet publish ${PROJECT}/${PROJECT}.csproj -c Release -o /app --no-restore \
 && test -f /app/newrelic/libNewRelicProfiler.so

FROM mcr.microsoft.com/dotnet/runtime:10.0
ARG PROJECT
WORKDIR /app
COPY --from=build /app .

# New Relic .NET agent (from the NewRelic.Agent NuGet package, published to ./newrelic).
# License key, app name and the rest of the agent settings come from env vars set in the Helm chart.
ENV CORECLR_ENABLE_PROFILING=1 \
    CORECLR_PROFILER={36032161-FFC0-4B61-B559-F6C5D41BAE5A} \
    CORECLR_NEWRELIC_HOME=/app/newrelic \
    CORECLR_PROFILER_PATH=/app/newrelic/libNewRelicProfiler.so \
    NEW_RELIC_LOG_DIRECTORY=/tmp/newrelic \
    APP_DLL=${PROJECT}.dll

USER $APP_UID
ENTRYPOINT ["sh", "-c", "exec dotnet \"$APP_DLL\""]
