FROM debian:trixie-slim@sha256:faa19aad47c2bab02ff384beff2e98af8a452d6a089015a639b502e123d48979
RUN apt-get update && apt-get install -y --no-install-recommends wine wine64 xvfb xauth x11-apps imagemagick xdotool python3 ca-certificates fonts-dejavu-core && rm -rf /var/lib/apt/lists/*
ENV WINEPREFIX=/opt/wineprefix WINEDEBUG=-all WINEDLLOVERRIDES="mscoree,mshtml="
RUN xvfb-run -a wineboot -i && wineserver -w
WORKDIR /src
