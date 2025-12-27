# Stage 1: Build and Publish (Native AOT)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

# Install Native AOT prerequisites
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
       clang zlib1g-dev

WORKDIR /src

# Copy csproj and restore
COPY ["Socks5Server/Socks5Server.csproj", "Socks5Server/"]
RUN dotnet restore "Socks5Server/Socks5Server.csproj"

# Copy everything else and build
COPY . .
WORKDIR "/src/Socks5Server"

# Publish for Linux x64 with Native AOT
# The .csproj already has <PublishAot>true</PublishAot>, so we just need to ensure the RID is correct.
RUN dotnet publish "Socks5Server.csproj" -c Release -r linux-x64 -o /app/publish

# Stage 2: Runtime (Minimal)
# using runtime-deps because the AOT app is self-contained and native
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS final
WORKDIR /app
EXPOSE 1080

COPY --from=build /app/publish .

# Run the native executable
ENTRYPOINT ["./Socks5Server"]
