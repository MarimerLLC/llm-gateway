FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json Directory.Build.props ./
COPY src/ src/
RUN dotnet publish src/LlmGateway -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN mkdir /data && chown app:app /data
WORKDIR /app
COPY --from=build /app .
# The aspnet image's non-root user.
USER app
ENV Urls=http://+:8080 Gateway__Database=/data/gateway.db
EXPOSE 8080
VOLUME /data
ENTRYPOINT ["dotnet", "LlmGateway.dll"]
