FROM mcr.microsoft.com/dotnet/sdk:8.0.428-bookworm-slim AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/DicodeConfigChecker.Core/ src/DicodeConfigChecker.Core/
COPY src/DicodeConfigChecker.Cloud/ src/DicodeConfigChecker.Cloud/
COPY assets/fonts/Vazirmatn-Regular.ttf assets/fonts/Vazirmatn-Regular.ttf
COPY channels.txt channels.txt
COPY deploy/paasta/sources.json deploy/paasta/sources.json
RUN dotnet publish src/DicodeConfigChecker.Cloud -c Release -o /build -p:EnableWindowsTargeting=false
COPY deploy/paasta/install-cores.sh /install-cores.sh
RUN apt-get update && apt-get install -y --no-install-recommends curl unzip ca-certificates \
    && sh /install-cores.sh /build/runtimes

FROM mcr.microsoft.com/dotnet/aspnet:8.0.34-bookworm-slim
WORKDIR /app
COPY --from=build /build/ /app/
RUN mkdir -p /data && chown 1654 /data
USER 1654
EXPOSE 8080
ENTRYPOINT ["dotnet", "DicodeConfigChecker.Cloud.dll"]
