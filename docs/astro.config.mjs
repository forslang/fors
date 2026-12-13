// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';

// The docs live under /docs on fors.sebastianvallin.se, leaving the root
// free for a showcase site.
const base = '/docs';

export default defineConfig({
	site: 'https://fors.sebastianvallin.se',
	base,
	trailingSlash: 'always',
	integrations: [
		starlight({
			title: 'Fors',
			description: 'A small programming language where data flows left to right.',
			social: [{ icon: 'github', label: 'GitHub', href: 'https://github.com/forslang/fors' }],
			customCss: ['./src/styles/custom.css'],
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
						{ label: 'Dates and times', slug: 'guide/time' },
						{ label: 'Structs', slug: 'guide/structs' },
						{ label: 'Enums and match', slug: 'guide/enums-and-match' },
						{ label: 'Optionals', slug: 'guide/optionals' },
						{ label: 'Errors with Result', slug: 'guide/errors' },
						{ label: 'Modules and projects', slug: 'guide/modules' },
						{ label: 'Testing', slug: 'guide/testing' },
						{ label: 'Web servers', slug: 'guide/servers' },
						{ label: 'Logging', slug: 'guide/logging' },
						{ label: 'Databases', slug: 'guide/databases' },
						{ label: 'Hashing and passwords', slug: 'guide/crypto' },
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
						{ label: 'Installing and deploying', slug: 'tools/deploying' },
					],
				},
				{
					// made by `fors doc src/content/docs/reference/std` from the standard library's doc comments
					label: 'Standard library',
					collapsed: true,
					items: [{ autogenerate: { directory: 'reference/std' } }],
				},
			],
		}),
	],
});
