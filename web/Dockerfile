FROM node:24.24.0-alpine AS build
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
ARG NPM_VERSION=12.2.3
WORKDIR /web
RUN apk update \
    && apk upgrade \
    && npm install --global --ignore-scripts --registry=https://registry.npmjs.org "npm@${NPM_VERSION}" \
    && test "$(npm --version)" = "${NPM_VERSION}"
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ .
RUN npm run build \
    && find dist -type f \( -name '*.js' -o -name '*.css' -o -name '*.html' -o -name '*.svg' -o -name '*.json' -o -name '*.webmanifest' \) \
        -size +1k -exec gzip -9 -k -n {} + \
    && node brotli-assets.mjs \
    && harness-record-container-packages apk

FROM nginx:1.31.11-alpine
COPY --chmod=0755 scripts/record-container-packages /usr/local/bin/harness-record-container-packages
RUN apk update \
    && apk upgrade \
    && test "$(nginx -v 2>&1)" = "nginx version: nginx/1.31.11" \
    && harness-record-container-packages apk
COPY deploy/nginx.conf /etc/nginx/conf.d/default.conf
COPY deploy/nginx-security-headers.conf /etc/nginx/snippets/harness-security-headers.conf
COPY --chmod=0755 deploy/nginx-proxy-key.sh /docker-entrypoint.d/15-harness-proxy-key.sh
COPY --chmod=0755 deploy/nginx-tls-watcher.sh /docker-entrypoint.d/16-harness-tls-watcher.sh
# harness-companion-proxy runs this same image with its own main configuration.
COPY deploy/nginx-companion.conf /etc/nginx/companion/default.conf
COPY --from=build /web/dist /usr/share/nginx/html
COPY --from=build /usr/share/harness/package-audit /usr/share/harness/package-audit/stages/web-build
RUN sed -i '/^user /d' /etc/nginx/nginx.conf \
    && sed 's#/etc/nginx/conf.d/\*.conf#/etc/nginx/companion/*.conf#' /etc/nginx/nginx.conf > /etc/nginx/nginx-companion.conf \
    && grep -q '/etc/nginx/companion/\*.conf' /etc/nginx/nginx-companion.conf \
    && chown -R nginx:nginx /var/cache/nginx /run
USER nginx
EXPOSE 80 8443
