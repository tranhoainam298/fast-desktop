# The old script modified a live installation and ran unsafe GUI tests.
# It is intentionally retired; no mutation claims are inherited.
[CmdletBinding()]
param()
Write-Error 'BLOCKED: no isolated, source-level mutation harness is provided. Run non-GUI tests with run_all_tests.ps1; do not count retired mutation results as release evidence.'
exit 2
