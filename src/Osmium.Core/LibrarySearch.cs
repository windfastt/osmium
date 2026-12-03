using System.Runtime.InteropServices;

// Every system library this assembly imports is looked for in System32 only, never beside the program, in the current
// folder or through PATH. Osmium's own native codecs are loaded by full path and are not affected.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
