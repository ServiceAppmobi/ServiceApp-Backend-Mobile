FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ServiceApp.Runtime.IntegrationProbe.csproj ./
RUN dotnet restore ServiceApp.Runtime.IntegrationProbe.csproj
COPY . ./
RUN dotnet publish ServiceApp.Runtime.IntegrationProbe.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "ServiceApp.Runtime.IntegrationProbe.dll"]
