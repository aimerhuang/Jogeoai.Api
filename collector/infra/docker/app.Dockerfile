ARG APP=collector
FROM node:24.22.3-bookworm-slim@sha256:dc26ae92c9fb15cf6b1d63e20f0944b2efe0f115b20e00be48fb23fceb061c54 AS build

ENV TURBO_TELEMETRY_DISABLED=1
RUN npm install --global pnpm@10.34.5
WORKDIR /app

COPY package.json pnpm-workspace.yaml pnpm-lock.yaml turbo.json tsconfig.json tsconfig.base.json ./
COPY apps ./apps
COPY packages ./packages
RUN pnpm install --frozen-lockfile
ARG APP
RUN pnpm --filter "@aivc/${APP}" build
# Retain the selected workspace packages in their original layout so pnpm links and the
# database package's SQL migrations resolve from the same paths in the runtime image.
RUN pnpm --filter-prod "@aivc/${APP}..." list --depth=-1 --parseable > /tmp/project-paths \
    && sed -i 's|^/app/||' /tmp/project-paths \
    && tar --exclude=node_modules --exclude="apps/${APP}/src" --exclude=tsup.config.ts \
           -cf /tmp/runtime.tar package.json pnpm-workspace.yaml pnpm-lock.yaml -T /tmp/project-paths \
    && mkdir /production && tar -xf /tmp/runtime.tar -C /production \
    && cd /production \
    && pnpm --filter-prod "@aivc/${APP}..." install --prod --offline --frozen-lockfile --ignore-scripts

FROM node:24.22.3-bookworm-slim@sha256:dc26ae92c9fb15cf6b1d63e20f0944b2efe0f115b20e00be48fb23fceb061c54 AS runtime
ENV NODE_ENV=production
WORKDIR /app
ARG APP
COPY --from=build /production ./
RUN if [ "$APP" = collector ]; then install -d -m 0700 -o node -g node /var/lib/aivc/spool; fi
USER node
