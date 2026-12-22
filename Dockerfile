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

# Trust the official AWS eu-west-2 RDS CA hierarchy. Keep certificate
# validation enabled in Microsoft.Data.SqlClient; never bypass TLS validation.
USER root
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl \
    && curl --fail --silent --show-error --location \
       https://truststore.pki.rds.amazonaws.com/eu-west-2/eu-west-2-bundle.pem \
       --output /tmp/rds-ca-bundle.pem \
    && mkdir -p /usr/local/share/ca-certificates/aws-rds \
    && awk ' \
       /-----BEGIN CERTIFICATE-----/ { n++; file=sprintf("/usr/local/share/ca-certificates/aws-rds/rds-%02d.crt", n) } \
       n > 0 { print > file } \
       /-----END CERTIFICATE-----/ { close(file) } \
       ' /tmp/rds-ca-bundle.pem \
    && update-ca-certificates \
    && rm -f /tmp/rds-ca-bundle.pem \
    && apt-get purge -y --auto-remove curl \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://+:5000
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 5000

COPY --from=build /app/publish .
# Official .NET 10 Linux images define APP_UID for the unprivileged app user.
USER $APP_UID

ENTRYPOINT ["dotnet", "ServiceApp.Mobile.Api.dll"]
