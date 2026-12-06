FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Server/KiriVoice.Server.csproj Server/
RUN dotnet restore Server/KiriVoice.Server.csproj
COPY Server/ Server/
RUN dotnet publish Server/KiriVoice.Server.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://0.0.0.0:10000
EXPOSE 10000
ENTRYPOINT ["dotnet", "KiriVoice.Server.dll"]
