# Merge d3b9fab (suites/007 wiring): evidence

Tree: the merge commit d3b9fab on main. Throwaway postgres:16.

- setup.sh: exit 0, all 5 suites (10/10, 20/20, 12/12, 7/7, 21/21). See setup.log.
- bin/status.sh: TESTS shows all five suites with exact counts. See status.txt.
- The dotnet and harness suites were not re-run: this merge touches no file either of them reads (setup.sh, CI yaml, status.sh, and the setup lines of two psql suites).
