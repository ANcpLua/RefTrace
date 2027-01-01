DOTNET ?= dotnet
UV ?= uv

.PHONY: check restore build test audit audit-catalog audit-test tools warnings purity layers pack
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
# Rider's warnings and errors, judged by `ref warnings --gate --rider-only` of the working tree after `build`
# compiled Release with warnings-as-errors. Runs from a copy, because its build in place writes to the folder
# the tool is built in.
warnings: build tools
	@set -eu; rm -rf artifacts/warnings-tool; cp -R artifacts/bin/RefTrace.Cli/release artifacts/warnings-tool; \
	$(DOTNET) artifacts/warnings-tool/RefTrace.Cli.dll warnings RefTrace.slnx --gate -c Release --rider-only
purity: build
	$(DOTNET) artifacts/bin/RefTrace.Cli/release/RefTrace.Cli.dll effects artifacts/bin/RefTrace.Model/release/RefTrace.Model.dll --pure
	@rc=0; git grep -n '"WD8901' -- '*.cs' || rc=$$?; test "$$rc" -eq 1
# The CLI's folder holds every module. Two namespaces that need each other fail here.
layers: build
	$(DOTNET) artifacts/bin/RefTrace.Cli/release/RefTrace.Cli.dll layers artifacts/bin/RefTrace.Cli/release/RefTrace.*.dll --cycles
check: test audit-test warnings purity layers
pack:
	$(DOTNET) pack src/RefTrace.Cli -c Release -o artifacts/packages "-bl:artifacts/pack-{}.binlog"
