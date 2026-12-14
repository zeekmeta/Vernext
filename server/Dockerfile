FROM node:24-alpine AS web
WORKDIR /src/web
COPY server/web/package.json server/web/package-lock.json ./
RUN npm ci
COPY server/web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS build
WORKDIR /src
RUN apt-get update \
    && apt-get install -y --no-install-recommends clang zlib1g-dev libsqlite3-dev \
    && rm -rf /var/lib/apt/lists/*
COPY Directory.Build.props LICENSE.txt ./
COPY sdk/src/ sdk/src/
COPY server/src/ server/src/
COPY --from=web /src/web/dist /src/server/web/dist
RUN dotnet publish server/src/Vernext.Server.csproj -c Release -r linux-x64 --self-contained true -o /out -p:PublishAot=true -p:StripSymbols=true -warnaserror

FROM mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute
RUN apt-get update \
    && apt-get install -y --no-install-recommends libsqlite3-0 \
    && rm -rf /var/lib/apt/lists/*
RUN useradd --create-home --uid 10001 vernext
WORKDIR /app
COPY --from=build /out/Vernext.Server /app/Vernext.Server
RUN mkdir /data && chown vernext:vernext /data
USER vernext
VOLUME ["/data"]
EXPOSE 8765
ENTRYPOINT ["/app/Vernext.Server", "--urls", "http://0.0.0.0:8765", "--data", "/data"]
