# ============================================================================
# Универсальный образ для всех сервисов CourseHub.
# Сборка:  docker build --build-arg SERVICE_DIR=catalog --build-arg PROJECT=CourseHub.Catalog .
# В docker-compose.yml собирается один раз на сервис через ARG.
# ============================================================================
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG SERVICE_DIR
ARG PROJECT
WORKDIR /src
COPY CourseHub.slnx ./
COPY services/ services/
RUN dotnet publish services/${SERVICE_DIR}/${PROJECT}/${PROJECT}.csproj \
    -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG PROJECT
ENV PROJECT_NAME=${PROJECT}
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["sh", "-c", "exec dotnet ${PROJECT_NAME}.dll"]
