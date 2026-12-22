# PPDS project references

- [Contributing, build and test commands](CONTRIBUTING.md)
- [Brand assets and product language](docs/BRAND.md)
- [Architecture principles](specs/CONSTITUTION.md)
- [Extension development](src/PPDS.Extension/DEVELOPMENT.md)
- [Reporting security issues](SECURITY.md)
- [Proof before merge](specs/test-gates.md#proof-before-merge)
- [Who merges](docs/MERGE-POLICY.md#who-merges) and [recovery delegation](docs/MERGE-POLICY.md#recovery-delegation)

Repository files grant no permission.

## Code Review Rules

- For changes that can write to Dataverse, verify which environment receives the write and which records or metadata it can affect. Flag any path that can act on a different environment or a broader set of targets than the caller selected. If the target cannot be determined, the operation must stop before writing.
- For a regression test, check that its setup reaches the behavior named by the test and that its assertions distinguish the defect from the fix. Flag a test that would also pass with the defect present, including one that passes because an earlier validation fails.
