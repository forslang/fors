# The documentation site, built with Bun and served by nginx.
# Build from the repository's root, since the docs read the VS Code
# extension's grammar to colour Fors code:
#   docker build -f docs/Dockerfile -t fors-docs .

FROM oven/bun:1 AS build
WORKDIR /repo/docs
COPY docs/package.json docs/bun.lock ./
RUN bun install --frozen-lockfile
COPY editors/vscode/syntaxes /repo/editors/vscode/syntaxes
COPY docs/ ./
RUN bun run build

FROM nginx:1.29-alpine
COPY docs/nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /repo/docs/dist /usr/share/nginx/html/docs
EXPOSE 80
