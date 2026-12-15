FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:d8c3a22b28ed802b2e458f9d4f77314219eb70068a337c9ce3f0f18f4bcfd006 AS build
WORKDIR /source
COPY . .
RUN dotnet restore src/Tronee.Api/Tronee.Api.csproj --locked-mode
RUN dotnet publish src/Tronee.Api/Tronee.Api.csproj --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:de062816ad71665f1ae3704818c92a0cdd49278c5764658f669ec04e3e3202fc
ARG REVISION
LABEL org.opencontainers.image.revision=$REVISION
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
COPY --from=build /out/ ./
COPY --chmod=0555 infra/app/check-api.sh /usr/local/bin/check-api
USER $APP_UID
ENTRYPOINT ["dotnet", "Tronee.Api.dll"]
