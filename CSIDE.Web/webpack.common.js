const path = require('path');
const { execFile } = require('child_process');

class TypeScriptCheckPlugin {
  apply(compiler) {
    let error;
    compiler.hooks.beforeCompile.tapPromise('TypeScriptCheckPlugin', () => new Promise((resolve) => {
      const tsc = path.join(path.dirname(require.resolve('typescript/package.json')), 'bin', 'tsc');
      execFile(process.execPath, [tsc, '--noEmit', '--pretty', 'false'], { cwd: __dirname }, (err, stdout, stderr) => {
        error = err ? new Error(`TypeScript check failed:\n${stdout}${stderr || (stdout ? '' : err.message)}`) : undefined;
        resolve();
      });
    }));
    compiler.hooks.thisCompilation.tap('TypeScriptCheckPlugin', (compilation) => {
      compilation.contextDependencies.add(path.resolve(__dirname, 'Scripts'));
      compilation.fileDependencies.add(path.resolve(__dirname, 'tsconfig.json'));
      if (error) compilation.errors.push(error);
    });
  }
}

module.exports = {
  plugins: [new TypeScriptCheckPlugin()],
  optimization: { emitOnErrors: false },
  entry: {
    editMap: './Scripts/EditMap.ts',
    miniMap: './Scripts/MiniMap.ts',
    routeSelectorMap: './Scripts/RouteSelectorMap.ts',
    locationFetcher: './Scripts/LocationFetcher.ts',
    download: './Scripts/Download.ts',
  },
  experiments: {
    outputModule: true,
  },
    output: {
        filename: 'js/[name].js',
      path: path.resolve(__dirname, 'wwwroot'),
      library: {
        type: "module",
      },
  },
    module: {
        rules: [
            {
                test: /\.([cm]?ts|tsx)$/,
                loader: 'esbuild-loader',
                options: { target: 'es2022' },
                exclude: /node_modules/,
            }
        ]
    },
}