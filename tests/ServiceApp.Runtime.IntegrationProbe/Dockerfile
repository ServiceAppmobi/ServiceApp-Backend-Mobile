FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY tests/ServiceApp.Runtime.IntegrationProbe/ServiceApp.Runtime.IntegrationProbe.csproj tests/ServiceApp.Runtime.IntegrationProbe/
RUN dotnet restore tests/ServiceApp.Runtime.IntegrationProbe/ServiceApp.Runtime.IntegrationProbe.csproj
COPY tests/ServiceApp.Runtime.IntegrationProbe/ tests/ServiceApp.Runtime.IntegrationProbe/
RUN dotnet publish tests/ServiceApp.Runtime.IntegrationProbe/ServiceApp.Runtime.IntegrationProbe.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "ServiceApp.Runtime.IntegrationProbe.dll"]
