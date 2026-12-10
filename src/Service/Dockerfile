# Build from the repo root:
#   docker build -f src/Service/Dockerfile -t load-tester-lying-service .

FROM mcr.microsoft.com/dotnet/sdk:11.0.100-resolute@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/Service/Service.csproj src/Service/
RUN dotnet restore src/Service/Service.csproj -r linux-x64
COPY src/Service/ src/Service/
RUN dotnet publish src/Service/Service.csproj -c Release -r linux-x64 --self-contained false --no-restore -o /app

# Not chiseled: the image keeps a shell, so the cgroup's CPU counters can be read with docker exec.
FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute@sha256:ec42ae2b180bd5ac1bb71d9aa746edacde13428a75ebc4d859917742a63edc30
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet", "Service.dll"]
