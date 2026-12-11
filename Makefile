DOTNET ?= dotnet
UV ?= uv

.PHONY: check restore build test audit audit-catalog audit-test tools warnings suppressions pack
build: restore
	$(DOTNET) build RefTrace.slnx -c Release --no-restore "-bl:artifacts/build-{}.binlog"
restore:
	$(DOTNET) restore RefTrace.slnx -p:Configuration=Release
test: build
	@set -eu; mkdir -p artifacts; results=$$(mktemp -d artifacts/test-results.XXXXXX); \
	$(DOTNET) test --solution RefTrace.slnx -c Release --no-build --report-trx --results-directory "$$results" "-bl:artifacts/test-{}.binlog"
audit: build
	$(DOTNET) run --project src/RefTrace.Cli -c Release --no-build -- review RefTrace.slnx
audit-catalog: build
	$(DOTNET) run --project src/RefTrace.Cli -c Release --no-build -- review RefTrace.slnx --catalog-only
audit-test:
	$(UV) run --frozen python -m unittest discover -s tooling/tests -v
tools:
	$(DOTNET) tool restore
# The build's and Rider's warnings and errors, judged by `ref warnings --gate` of the working tree in the configuration
# that `build` compiles. It runs from a copy, because its build in place writes to the folder the tool is built in.
warnings: build tools
	@set -eu; rm -rf artifacts/warnings-tool; cp -R artifacts/bin/RefTrace.Cli/release artifacts/warnings-tool; \
	$(DOTNET) artifacts/warnings-tool/RefTrace.Cli.dll warnings RefTrace.slnx --gate -c Release
# Every suppression of this solution hides something and says why it stays: `ref suppressions --gate` of the working
# tree, from a copy for the same reason as `warnings`.
suppressions: build
	@set -eu; rm -rf artifacts/suppressions-tool; cp -R artifacts/bin/RefTrace.Cli/release artifacts/suppressions-tool; \
	$(DOTNET) artifacts/suppressions-tool/RefTrace.Cli.dll suppressions RefTrace.slnx --gate -c Release
check: test audit-test warnings suppressions
pack:
	$(DOTNET) pack src/RefTrace.Cli -c Release -o artifacts/packages "-bl:artifacts/pack-{}.binlog"
