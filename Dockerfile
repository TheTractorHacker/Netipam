# ---- React front end ----
FROM node:22-alpine AS web
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# vite.config.ts writes to ../Netipam/wwwroot/app
RUN mkdir -p /Netipam && npm run build

# ---- .NET app ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Netipam/Netipam.csproj Netipam/
COPY Netipam.Postgres/Netipam.Postgres.csproj Netipam.Postgres/
RUN dotnet restore Netipam.Postgres/Netipam.Postgres.csproj -r linux-x64

COPY . .
COPY --from=web /Netipam/wwwroot/app /src/Netipam/wwwroot/app
# linux-x64 only: drops the native SQLite builds for every other platform from the image.
RUN dotnet publish Netipam/Netipam.csproj -c Release -r linux-x64 --self-contained false -o /app/publish /p:UseAppHost=false \
 && dotnet publish Netipam.Postgres/Netipam.Postgres.csproj -c Release -r linux-x64 --self-contained false -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:7088

COPY --from=build /app/publish .

VOLUME ["/data"]
EXPOSE 7088

ENTRYPOINT ["dotnet", "Netipam.dll"]
