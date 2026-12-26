FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Settings.csproj packages.lock.json ./
RUN dotnet restore --locked-mode
COPY *.cs ./
RUN dotnet publish -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
RUN mkdir -p /state && chown "$APP_UID" /state
ENV ASPNETCORE_HTTP_PORTS=8080 SETTINGS_DB=/state/settings.db
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Settings.dll"]
