# The queue of consider-it-done in a container. It is built with the root of the repository as its
# context, which holds Directory.Build.props and the project the queue builds on:
#
#   docker build -f src/ConsiderItDone.Queue/Dockerfile -t ghcr.io/dominique-boerner/cid-queue .
#
# It listens on 8080 and keeps the tasks in /data, a volume, so that they outlive the container and
# an update. It runs as the user "app" of the .NET image (UID 1654), not as root; a folder of the host
# mounted as /data has to be writable by that UID. The token is set when it is started:
# CID_QUEUE_TOKEN.

# Built on the platform of the machine that builds and compiled for the one asked for, so that an
# image for arm64 needs no emulation on an amd64 machine.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /source

# The projects alone first: their packages are restored again only where one of them changed.
COPY Directory.Build.props ./
COPY src/ConsiderItDone.Core/ConsiderItDone.Core.csproj src/ConsiderItDone.Core/
COPY src/ConsiderItDone.Queue/ConsiderItDone.Queue.csproj src/ConsiderItDone.Queue/
RUN dotnet restore src/ConsiderItDone.Queue -a $TARGETARCH

COPY src/ConsiderItDone.Core/ src/ConsiderItDone.Core/
COPY src/ConsiderItDone.Queue/ src/ConsiderItDone.Queue/
RUN dotnet publish src/ConsiderItDone.Queue -c Release -a $TARGETARCH --no-restore -o /app

# The folder for the tasks, made here: the stage below runs nothing, so that it needs no emulation either.
RUN mkdir /data

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source=https://github.com/dominique-boerner/consider-it-done
LABEL org.opencontainers.image.description="The queue of consider-it-done: tasks come in with a POST, and the cid of each developer takes them."

# The commit it was built from, as CI names it: sha- and its first seven characters. Built without
# it, the image names no version, rather than the one of Ubuntu the .NET image brings.
ARG VERSION=
LABEL org.opencontainers.image.version=$VERSION
WORKDIR /app
COPY --from=build /app .

# A new volume takes the owner of the folder it is mounted on; owned by root, the queue could not
# write to it.
COPY --from=build --chown=$APP_UID:$APP_UID /data /data
ENV CID_QUEUE_DATA=/data
ENV ASPNETCORE_HTTP_PORTS=8080
VOLUME /data
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "cid-queue.dll"]
