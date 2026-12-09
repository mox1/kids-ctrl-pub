# The KidsCtrl server as a container image. Build it from the unpacked package folder (the one this file is in):
#   docker compose build          (docker-compose.yml, next to this file)
#   docker build -t kidsctrl-server:@VERSION@ .
#
# runtime-deps: the server brings its own .NET and needs only glibc, OpenSSL, CA certificates and tzdata (the family's
# time zone). Not the "chiseled" tag without "-extra" (no time zones: only UTC would work) and not Alpine (no glibc).
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0
WORKDIR /opt/kidsctrl
# --chmod: a package unpacked on Windows loses the "program" mark.
COPY --chmod=755 kidsctrl-server ./
COPY --chmod=644 libe_sqlite3.so ./
COPY --chmod=755 downloads/ ./downloads/
# The data folder belongs to the image's unprivileged "app" user ($APP_UID = 1654); a new volume takes this ownership.
RUN mkdir -p /var/lib/kidsctrl && chown $APP_UID /var/lib/kidsctrl && chmod 700 /var/lib/kidsctrl
# ASPNETCORE_HTTP_PORTS: the base image sets 8080, which the server (HTTPS only, on its own port) would warn about at
# every start.
ENV KIDSCTRL_DATA=/var/lib/kidsctrl \
    DOTNET_EnableDiagnostics=0 \
    ASPNETCORE_HTTP_PORTS=""
USER $APP_UID
EXPOSE 8443
ENTRYPOINT ["/opt/kidsctrl/kidsctrl-server"]
CMD ["run", "--port", "8443"]
