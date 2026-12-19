# Build from the repository root: docker build -f src/F1Game.Api/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props ./
COPY src/ src/
RUN dotnet publish src/F1Game.Api/F1Game.Api.csproj -c Release -o /app --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# SQLite file lives on a volume so results survive a redeploy.
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DatabasePath=/data/f1game.db
RUN mkdir -p /data && chown app:app /data
VOLUME /data
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "F1Game.Api.dll"]
