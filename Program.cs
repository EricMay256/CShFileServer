using TestProject.Hosting;

// The whole pipeline lives in FileBrowserApp so tests can start the real app; see Hosting/FileBrowserApp.cs.
FileBrowserApp.Build(args).Run();
