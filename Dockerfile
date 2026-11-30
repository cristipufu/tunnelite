# Build from the repository root: docker build -f Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Tunnelite.Server/ src/Tunnelite.Server/
COPY src/Shared/ src/Shared/
RUN dotnet publish src/Tunnelite.Server/Tunnelite.Server.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
LABEL org.opencontainers.image.source="https://github.com/cristipufu/tunnelite" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.description="Tunnelite relay"
ENTRYPOINT ["dotnet", "Tunnelite.Server.dll"]
