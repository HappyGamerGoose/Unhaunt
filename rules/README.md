# Rules

One YAML file per rule, data only. A rule plus its test case is a complete contribution.

```yaml
id: npm-cache
title: npm cache
match: "%LOCALAPPDATA%\\npm-cache\\_cacache"
owner: [node.exe, npm.exe]     # must be closed
reason: rebuildable_cache      # or old_diagnostic_file
min_age_days: 7
test: fixtures/npm-cache
review_by: 2027-12             # rules expire unless re-checked
```

- `match` is a folder. It starts with a variable, and `*` stands for exactly one whole folder name.
- `files` narrows it to file names, for example `"*.dmp"`.
- `keep_personal: true` leaves out documents, photos and databases. Temp folders need it.
- The test lists files with an age, and whether each one `goes` or `stays`. Every rule needs both.
- Write rules from your own knowledge of the app. Do not copy definitions from GPL cleaners.

`tools/dn.sh run --project tools/RulePacker` checks every rule, runs its test and writes the signed pack.
The private key stays out of the repository, in `.tools/keys/rules-private.pem`.
