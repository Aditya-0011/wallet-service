FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405-alpine3.25 AS build
ARG BUILD_CONFIGURATION=Release
ARG TARGETARCH

WORKDIR /src

COPY ["wallet.csproj", "./"]

RUN dotnet nuget add source "https://nuget.pkg.github.com/Aditya-0011/index.json" -n github

RUN --mount=type=secret,id=GITHUB_TOKEN \
    --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    NuGetPackageSourceCredentials_github="Username=Aditya-0011;Password=$(cat /run/secrets/GITHUB_TOKEN)" \
    dotnet restore "wallet.csproj" -a $TARGETARCH

COPY . .

RUN --mount=type=secret,id=GITHUB_TOKEN \
    --mount=type=cache,id=nuget,target=/root/.nuget/packages \
    NuGetPackageSourceCredentials_github="Username=Aditya-0011;Password=$(cat /run/secrets/GITHUB_TOKEN)" \
    dotnet publish "wallet.csproj" -c $BUILD_CONFIGURATION -a $TARGETARCH \
    --self-contained \
    -p:PublishTrimmed=true \
    -p:TrimMode=partial \
    -p:InvariantGlobalization=true \
    -p:PublishReadyToRun=true \
    -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0.16-alpine3.25 AS final
RUN apk add --no-cache tzdata
WORKDIR /app

COPY --from=build /app/publish .

ENV DOTNET_EnableDiagnostics=0

ARG VERSION=dev
ENV APP_VERSION=$VERSION

USER $APP_UID

EXPOSE 7297

ENTRYPOINT ["./wallet"]
