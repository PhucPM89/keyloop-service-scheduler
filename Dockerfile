FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY src/ServiceScheduler.Api/ServiceScheduler.Api.csproj src/ServiceScheduler.Api/
RUN dotnet restore src/ServiceScheduler.Api/ServiceScheduler.Api.csproj

COPY src/ServiceScheduler.Api/ src/ServiceScheduler.Api/
RUN dotnet publish src/ServiceScheduler.Api/ServiceScheduler.Api.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish .

# Run as built-in non-root user on port 8080 (.NET 8 security best practice)
USER $APP_UID
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "ServiceScheduler.Api.dll"]
