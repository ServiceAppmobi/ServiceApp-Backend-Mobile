# Multi-stage Linux build for ServiceApp Mobile WebService (.NET 10)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ServiceApp.Mobile.slnx ./
COPY src/ServiceApp.Mobile.Api/ServiceApp.Mobile.Api.csproj src/ServiceApp.Mobile.Api/
RUN dotnet restore src/ServiceApp.Mobile.Api/ServiceApp.Mobile.Api.csproj

COPY src/ServiceApp.Mobile.Api/ src/ServiceApp.Mobile.Api/
RUN dotnet publish src/ServiceApp.Mobile.Api/ServiceApp.Mobile.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:5000
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 5000

COPY --from=build /app/publish .
# Official .NET 10 Linux images define APP_UID for the unprivileged app user.
USER $APP_UID

ENTRYPOINT ["dotnet", "ServiceApp.Mobile.Api.dll"]
