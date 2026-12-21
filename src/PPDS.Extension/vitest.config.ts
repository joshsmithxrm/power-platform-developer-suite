import { defaultExclude, defineConfig } from 'vitest/config';

const monaco = 'tools/monaco-sanitizer.test.mjs';

export default defineConfig({
    test: {
        globals: false,
        // Finish the real Monaco bundle before parallel unit workers compete for resources.
        projects: [
            {
                extends: true,
                test: {
                    name: 'monaco',
                    include: [monaco],
                    sequence: { groupOrder: 1 },
                },
            },
            {
                extends: true,
                test: {
                    name: 'unit',
                    include: ['src/**/*.test.ts', 'tools/**/*.test.mjs'],
                    exclude: [...defaultExclude, monaco],
                    sequence: { groupOrder: 2 },
                },
            },
        ],
    },
});
