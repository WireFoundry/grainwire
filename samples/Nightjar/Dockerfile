# The heist sample as one image: the page and its server. Build it from the repository root, whose TypeScript client and
# server packages it is compiled against:
#
#   docker build -f samples/Nightjar/Dockerfile -t nightjar .
#   docker run --rm -p 127.0.0.1:5500:8080 nightjar

FROM node:24-slim AS page
WORKDIR /repo
COPY clients/ts clients/ts
RUN cd clients/ts && npm ci && npm run build
COPY samples/Nightjar/Nightjar.WebClient samples/Nightjar/Nightjar.WebClient
RUN cd samples/Nightjar/Nightjar.WebClient && npm ci && npm run build

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS server
WORKDIR /repo
COPY .editorconfig global.json Directory.Build.props Directory.Packages.props ./
COPY src src
COPY samples/Nightjar samples/Nightjar
COPY --from=page /repo/samples/Nightjar/Nightjar.Server/wwwroot samples/Nightjar/Nightjar.Server/wwwroot
RUN dotnet publish samples/Nightjar/Nightjar.Server -c Release -f net11.0 -p:SkipPage=true -o /app

# Orleans listens on the loopback address only, so port 8080 is all there is to reach.
FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=server /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "NightjarSample.Server.dll"]
