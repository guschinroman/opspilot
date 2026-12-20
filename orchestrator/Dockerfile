# Builds either service of the solution: PROJECT=OpsPilot.Api (default) or PROJECT=OpsPilot.InfraMcp
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT=OpsPilot.Api
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1
COPY global.json ./
COPY src/${PROJECT}/${PROJECT}.csproj src/${PROJECT}/
RUN dotnet restore src/${PROJECT}/${PROJECT}.csproj
COPY src/${PROJECT}/ src/${PROJECT}/
RUN dotnet publish src/${PROJECT}/${PROJECT}.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG PROJECT=OpsPilot.Api
WORKDIR /app
COPY --from=build /app .
RUN mkdir /data && chown app /data
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    ConnectionStrings__Db="Data Source=/data/opspilot.db" \
    APP_DLL=${PROJECT}.dll
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet $APP_DLL"]
