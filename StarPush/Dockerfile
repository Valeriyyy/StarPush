FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS base
WORKDIR /app
EXPOSE 5000 5001

# Use amd64 platform for build stage to avoid protoc ARM64 issues
FROM --platform=linux/amd64 mcr.microsoft.com/dotnet/sdk:11.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["StarPush/StarPush.csproj", "StarPush/"]
COPY ["Database/Database.csproj", "Database/"]
RUN dotnet restore "StarPush/StarPush.csproj"
COPY . .
WORKDIR "/src/StarPush"
RUN dotnet publish "./StarPush.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:5000;https://+:5001
ENV ASPNETCORE_ENVIRONMENT=Production
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "StarPush.dll"]
