# Imagen de la prueba de caos: el publicado autocontenido (linux-x64) mas iproute2 (tc netem) e iptables (particiones). chaos.ps1 la
# construye con el contexto en su carpeta de salida: publish/ y debs/. Si debs/ trae los .deb (red lenta hacia los espejos de Debian), se
# instalan de ahi; si esta vacia, con apt.
FROM debian:13-slim
COPY debs/ /tmp/debs/
RUN if ls /tmp/debs/*.deb >/dev/null 2>&1; then dpkg -i /tmp/debs/*.deb; \
    else apt-get update && apt-get install -y --no-install-recommends iproute2 iptables; fi \
 && rm -rf /tmp/debs /var/lib/apt/lists/*
COPY publish/ /app/
RUN chmod +x /app/LiteSpeedLink.Grains.Chaos
ENTRYPOINT ["/app/LiteSpeedLink.Grains.Chaos"]
