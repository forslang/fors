# Fors documentation

The user's guide and reference for Fors, built with [Starlight](https://starlight.astro.build).
Code blocks marked `fors` are coloured with the VS Code extension's grammar
(`editors/vscode/syntaxes/fors.tmLanguage.json`).

```sh
bun install
bun run dev      # http://localhost:4321
bun run build    # the static site, in dist/
```

Pages are Markdown in `src/content/docs/`; the sidebar is in `astro.config.mjs`.

The site is served under `/docs` (Astro's `base`), so link between pages
with relative links (`../errors/`), not from the root (`/guide/errors/`).

It is deployed from `docs/Dockerfile`, built from the repository's root:

```sh
docker build -f docs/Dockerfile -t fors-docs .
docker run --rm -p 8080:80 fors-docs   # http://localhost:8080/docs/
```
