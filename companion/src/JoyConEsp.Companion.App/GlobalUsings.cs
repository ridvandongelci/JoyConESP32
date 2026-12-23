// WPF projects drop System.IO from the implicit usings (Path clashes with
// System.Windows.Shapes.Path). Code-behind never imports Shapes, so bring it back.
global using System.IO;
