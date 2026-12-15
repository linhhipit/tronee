FROM docker.io/library/node:24.24.0-bookworm-slim@sha256:987aaf3d2df4ec9686fff519d7a4f88b30843b1eed8576c14a045db49fcced96 AS build
WORKDIR /web
COPY src/Tronee.Web/package.json src/Tronee.Web/package-lock.json ./
RUN npm ci --ignore-scripts
COPY src/Tronee.Web/ ./
RUN npm run build

FROM docker.io/library/nginx:stable-alpine@sha256:e34b30a4e3653605a212b827a52133b54fb40b187547e5899ecd5f0cbe5f9e90
ARG REVISION
LABEL org.opencontainers.image.revision=$REVISION
RUN printf '%s\n' "$REVISION" > /usr/share/nginx/html/_revision
COPY --from=build /web/dist/ /usr/share/nginx/html/
COPY infra/app/nginx.conf /etc/nginx/nginx.conf
USER nginx
EXPOSE 8080
ENTRYPOINT ["nginx", "-g", "daemon off;"]
