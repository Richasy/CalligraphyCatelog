FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props CalligraphyCatelog.slnx ./
COPY src/ src/
COPY data/seeds/ data/seeds/
COPY data/sources/ data/sources/
RUN dotnet publish src/CalligraphyCatelog.Server/CalligraphyCatelog.Server.csproj -c Release -o /app/publish -p:NuGetAudit=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://+:8080
ENV CalligraphyCatalog__DatabasePath=/var/lib/calligraphy-catelog/catalog.db
VOLUME ["/var/lib/calligraphy-catelog"]
EXPOSE 8080
ENTRYPOINT ["dotnet", "CalligraphyCatelog.Server.dll"]
