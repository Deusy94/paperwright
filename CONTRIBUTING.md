# Contributing

Bug reports, ideas and pull requests are welcome.

## Report a problem

Open an [issue](https://github.com/Deusy94/paperwright/issues) with the version of Paperwright, your system, what you did and what happened instead. The last lines of `errors.log` help too; the [README](README.md#use) says where it is.

Issues are public. Attach a PDF or a signature only if everyone may see it. A small made-up PDF that shows the same problem is best.

## Change something

For anything larger than a small fix, open an issue first, so that the work isn't done for nothing.

1. Fork the repository and make a branch from `main`.
2. Make the change. The README has the [commands to build and run](README.md#build) and explains [where things are](README.md#layout).
3. Add a test for a new feature or a fixed bug, and run `dotnet test`.
4. Update the README if people will use the app differently.
5. Open a pull request that says what changes for the user, and why.

Please keep to these:

- **Saving must never damage a PDF.** Read [how saving works](README.md#how-saving-works) before you change it, and test it with a reopened file.
- **The app works offline.** It sends nothing anywhere, with one exception that is off until the user chooses it: a time service that confirms when a certificate signature was made. It gets a fingerprint of the signature and nothing else.
- **Windows and Linux** both have to work. A test for only one of them says so with `Assert.SkipUnless(OperatingSystem.IsLinux(), "…")`.
- **New components** need a licence that allows free and commercial use. Add them to `THIRD-PARTY-NOTICES.md` and `THIRD-PARTY-LICENSES.txt`.
- **Test files** in `tests/Paperwright.Tests/Fixtures` contain no real documents or personal details.

## Tests

`dotnet test` runs everything, without opening a window. On Linux, the tests for HEIC and TIFF pictures are skipped unless the libraries are there: `sudo apt install libheif1 libheif-plugin-libde265 libtiff6`.

To look at the windows as the tests see them, set `PAPERWRIGHT_SHOTS` to an existing folder. The tests save pictures there.

GitHub runs the tests on Windows and Linux for each pull request and each merge into `main`. It also builds the packages, installs them and starts the app; you can download them from the page of the run. When a pull request or merge changes only documentation (`.md` files and `LICENSE`), none of this runs.

## Releases

To release a new version, raise `<Version>` in `Directory.Build.props` in the pull request. When that is merged into `main` and all of the above has passed, GitHub adds the tag (such as `v1.2.3`) and puts the packages on the [Releases page](https://github.com/Deusy94/paperwright/releases). A merge that leaves the version as it is releases nothing.

All steps are in [tests.yml](.github/workflows/tests.yml).

## Licence

Your contribution is published under the [MIT licence](LICENSE) of the project.
