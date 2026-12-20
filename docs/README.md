# NetCalc documentation site

The documentation published at https://sebastienros.github.io/netcalc/, built by
[Douze](https://sebastienros.github.io/douze/) from this folder, including auto-generated `.NET` API reference pages
via Douze's built-in `dotnet-api` step.

## Build and preview locally

Install Douze:

```shell
curl -fsSL https://raw.githubusercontent.com/sebastienros/douze/main/install.sh | sh -s -- --preview
```

From the root of the repository, build `NetCalc` to populate `docs/_api/` with `NetCalc.dll` and `NetCalc.xml`, then run Douze:

```shell
dotnet build src/NetCalc/NetCalc.csproj -c Release -f net11.0
mkdir -p docs/_api
cp src/NetCalc/bin/Release/net11.0/NetCalc.dll src/NetCalc/bin/Release/net11.0/NetCalc.xml docs/_api/

douze serve -s docs        # http://localhost:8080/netcalc/, rebuilt on every change
douze -s docs              # writes docs/_site; the site is docs/_site/netcalc
```
