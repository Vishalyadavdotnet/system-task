# Stage 1: Dependencies
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS deps
WORKDIR /src

COPY SRAAS.Api.csproj ./
RUN dotnet restore SRAAS.Api.csproj

# Stage 2: Build
FROM deps AS build
WORKDIR /src

COPY . ./
RUN dotnet publish SRAAS.Api.csproj -c Release -o /app/publish --no-restore

# Stage 3: Run (lightweight Alpine runtime image)
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS final
WORKDIR /app

# Needed for docker-compose healthcheck
RUN apk add --no-cache curl

COPY --from=build /app/publish .

# Run as built-in non-root user
USER $APP_UID

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "SRAAS.Api.dll"]
