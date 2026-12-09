# 1. Kompilieren
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY MesseApi.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish MesseApi.csproj -c Release --no-restore -o /app

# 2. Schlankes Image nur zum Ausführen
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
RUN mkdir /data && chown app /data
ENV DATEN_ORDNER=/data
USER app
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=10s --start-period=10s CMD ["dotnet", "MesseApi.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "MesseApi.dll"]
