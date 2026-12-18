# BurgerFlow.Api — рецепт контейнера для Railway (ПР7). Выполнил: Михель Павел, группа ПО-43
# Версия .NET — как в проекте: net8.0 -> 8.0
ARG DOTNET_VERSION=8.0
# Этап 1: сборка. Заготовка с .NET SDK
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
WORKDIR /src
COPY *.csproj ./
RUN dotnet restore
COPY . ./
RUN dotnet publish -c Release -o /app/out
# Этап 2: запуск. Лёгкая заготовка, где .NET умеет только запускать
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}
WORKDIR /app
COPY --from=build /app/out ./
ENTRYPOINT ["dotnet", "BurgerFlow.Api.dll"]
