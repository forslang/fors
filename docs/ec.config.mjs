// @ts-check
import fs from 'node:fs';
import { defineEcConfig } from '@astrojs/starlight/expressive-code';

// Code blocks (Expressive Code). Kept here rather than in astro.config.mjs,
// since these options hold functions, which that file can't pass on.

// Fors code blocks are coloured with the VS Code extension's own grammar,
// so the editor and the docs never disagree.
const forsGrammar = JSON.parse(
	fs.readFileSync(new URL('../editors/vscode/syntaxes/fors.tmLanguage.json', import.meta.url), 'utf-8'),
);

// A colour for each code theme: dark, then light (Expressive Code needs
// real colours, not CSS variables).
/** @param {string} dark @param {string} light */
const zinc = (dark, light) => (/** @type {{ theme: { type: string } }} */ { theme }) =>
	theme.type === 'dark' ? dark : light;

export default defineEcConfig({
	themes: ['github-dark-default', 'github-light-default'],
	shiki: {
		langs: [{ ...forsGrammar, name: 'fors' }],
	},
	styleOverrides: {
		borderRadius: '0.75rem',
		borderColor: zinc('#27272a', '#e4e4e7'),
		codeFontFamily: "'Geist Mono Variable', ui-monospace, monospace",
		codeFontSize: '0.875rem',
		codeLineHeight: '1.7',
		codeBackground: zinc('#111113', '#fafafa'),
		uiFontFamily: "'Geist Variable', ui-sans-serif, system-ui, sans-serif",
		frames: {
			shadowColor: 'transparent',
			frameBoxShadowCssValue: 'none',
			editorTabBarBackground: zinc('#111113', '#fafafa'),
			editorActiveTabBackground: zinc('#111113', '#fafafa'),
			editorActiveTabIndicatorTopColor: 'transparent',
			editorTabBarBorderBottomColor: zinc('#27272a', '#e4e4e7'),
			terminalBackground: zinc('#111113', '#fafafa'),
			terminalTitlebarBackground: zinc('#111113', '#fafafa'),
			terminalTitlebarBorderBottomColor: zinc('#27272a', '#e4e4e7'),
			terminalTitlebarDotsOpacity: '0.35',
		},
	},
});
