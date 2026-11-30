using System.Runtime.CompilerServices;

// API acceptance tests exercise explicit composition without publishing it as a public API.
[assembly: InternalsVisibleTo("Andril.SecurityTests")]
