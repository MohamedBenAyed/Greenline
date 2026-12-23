# Support

## Ask a question

[Open a blank issue](https://github.com/MohamedBenAyed/Greenline/issues/new) and describe what you are trying to do. Check the [open and closed issues](https://github.com/MohamedBenAyed/Greenline/issues?q=is%3Aissue) and the [limitations](README.md#limitations) first: the answer may already be there.

## Report a bug

1. If the results look wrong or out of date, [clean the shadow copy](#clean-the-shadow-copy) and check that the problem is still there.
2. [Copy the Greenline output](#copy-the-greenline-output).
3. Fill in the [Bug form](https://github.com/MohamedBenAyed/Greenline/issues/new?template=bug.yml). Besides the output, it asks for:
   - your Greenline version: Extensions view → **Greenline**
   - your .NET SDK version: run `dotnet --version` in the project folder
   - your VS Code version: **Help → About** (macOS: **Code → About Visual Studio Code**)

A small project that reproduces the problem helps a lot.

## Copy the Greenline output

1. Open the Command Palette (`Ctrl+Shift+P`, macOS: `Cmd+Shift+P`) and run **Greenline: Show output**.
2. Reproduce the problem, so that the output contains it.
3. Click in the output, select all (`Ctrl+A`, macOS: `Cmd+A`) and copy.

Issues are public. The output can contain file paths, test names, failure messages and build errors from your project: **remove anything confidential** before posting.

## Clean the shadow copy

Greenline builds and tests a private copy of your workspace. To delete this copy and start again, run **Greenline: Clean shadow copy and restart** from the Command Palette. If Greenline asks you to start the engine first, run **Greenline: Start engine**, then clean again.

Your own files and `bin/obj` folders are not touched. The next run is a full one, so it takes longer than usual.
