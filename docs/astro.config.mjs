// @ts-check
import fs from 'node:fs';
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';

// Fors code blocks are coloured with the VS Code extension's own grammar,
// so the editor and the docs never disagree.
const forsGrammar = JSON.parse(
	fs.readFileSync(new URL('../editors/vscode/syntaxes/fors.tmLanguage.json', import.meta.url), 'utf-8'),
);

// https://astro.build/config
export default defineConfig({
	integrations: [
		starlight({
			title: 'Fors',
			description: 'A small programming language where data flows left to right.',
			social: [{ icon: 'github', label: 'GitHub', href: 'https://github.com/Sebbev/fors-lang' }],
			expressiveCode: {
				shiki: {
					langs: [{ ...forsGrammar, name: 'fors' }],
				},
			},
			sidebar: [
				{
					label: 'Start here',
					items: [{ label: 'Getting started', slug: 'start/getting-started' }],
				},
				{
					label: 'Guide',
					items: [
						{ label: 'Flow and pipes', slug: 'guide/flow' },
						{ label: 'Values and bindings', slug: 'guide/bindings' },
						{ label: 'Types', slug: 'guide/types' },
						{ label: 'Functions and lambdas', slug: 'guide/functions' },
						{ label: 'Control flow', slug: 'guide/control-flow' },
						{ label: 'Lists, maps, sets and tuples', slug: 'guide/collections' },
						{ label: 'Text', slug: 'guide/text' },
						{ label: 'Structs', slug: 'guide/structs' },
						{ label: 'Enums and match', slug: 'guide/enums-and-match' },
						{ label: 'Optionals', slug: 'guide/optionals' },
						{ label: 'Errors with Result', slug: 'guide/errors' },
						{ label: 'Modules and projects', slug: 'guide/modules' },
						{ label: 'Testing', slug: 'guide/testing' },
					],
				},
				{
					label: 'Experimental',
					items: [
						{ label: 'Traits and derives', slug: 'experimental/traits' },
						{ label: 'Attributes and reflection', slug: 'experimental/reflection' },
						{ label: 'Code run while compiling', slug: 'experimental/comptime' },
						{ label: 'Tasks and channels', slug: 'experimental/tasks' },
						{ label: 'Watch and hot reload', slug: 'experimental/hot-reload' },
					],
				},
				{
					label: 'Tools',
					items: [
						{ label: 'The fors command', slug: 'tools/command' },
						{ label: 'Editor support', slug: 'tools/editor' },
					],
				},
				{
					label: 'Reference',
					items: [{ label: 'Standard library', slug: 'reference/standard-library' }],
				},
			],
		}),
	],
});
