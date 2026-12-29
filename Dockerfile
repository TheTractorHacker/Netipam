# Base images are pinned by digest so a build is reproducible; .github/dependabot.yml proposes updates.
# ---- React front end ----
FROM node:22-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400 AS web
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# vite.config.ts writes to ../Netipam/wwwroot/app
RUN mkdir -p /Netipam && npm run build

# ---- .NET app ----
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src

COPY Netipam/Netipam.csproj Netipam/
COPY Netipam.Postgres/Netipam.Postgres.csproj Netipam.Postgres/
RUN dotnet restore Netipam.Postgres/Netipam.Postgres.csproj -r linux-x64

COPY . .
COPY --from=web /Netipam/wwwroot/app /src/Netipam/wwwroot/app
# linux-x64 only: drops the native SQLite builds for every other platform from the image.
RUN dotnet publish Netipam/Netipam.csproj -c Release -r linux-x64 --self-contained false -o /app/publish /p:UseAppHost=false \
 && dotnet publish Netipam.Postgres/Netipam.Postgres.csproj -c Release -r linux-x64 --self-contained false -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS final
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:7088
# Default to the data volume (the app folder is not writable by the app user).
ENV ConnectionStrings__Default="Data Source=/data/Netipam.db"

COPY --from=build /app/publish .

VOLUME ["/data"]
EXPOSE 7088

# Starts as root, fixes ownership of /data, then runs the app as the unprivileged "app" user.
COPY --chmod=755 docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh
ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
