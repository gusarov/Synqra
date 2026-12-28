using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Synqra.CodeRules.Tests;

// One enum as the scan saw it: its project, its first member whose value is 0, if any, and its Windows API mirror comment, if any.
public sealed record ScannedEnum(
	string Project
	, string FullName
	, string File
	, int Line
	, string? ZeroMember
	, bool HasUnresolvedValue
	, string? MirrorComment
	, string? MalformedMirrorComment
	, bool ProjectImportsNativeApi
	)
{
	// The exception lists name an enum with its project: a same-named enum in another project is a different entry.
	public string Key => $"{Project}: {FullName}";
}

// Reads every C# file and every Razor @code block under a root with Roslyn, so projects no test loads (Windows, MAUI, Tower) are seen too.
public sealed class EnumScanner
{
	readonly string _probePrefix = "class C";

	readonly string _root;
	readonly string[] _skippedPaths;
	readonly string[] _skippedFolders = ["bin", "obj", ".git", ".vs", "node_modules"];
	readonly CSharpParseOptions _options = new(LanguageVersion.Preview);
	readonly Regex _codeBlockStart = new(@"@(code|functions)\s*\{", RegexOptions.Compiled);
	readonly Regex _namespaceDirective = new(@"^\s*@namespace\s+([\w.]+)", RegexOptions.Compiled | RegexOptions.Multiline);
	readonly Regex _rootNamespaceProperty = new(@"<RootNamespace>\s*([\w.]+)\s*</RootNamespace>", RegexOptions.Compiled);
	readonly Regex _conditionDirective = new(@"^\s*#\s*(?:if|elif)\b(.*)$", RegexOptions.Compiled | RegexOptions.Multiline);
	readonly Regex _identifier = new(@"[A-Za-z_]\w*", RegexOptions.Compiled);
	// The one wording that marks an enum copying a Windows API type: "// Mirrors Win32 MONITOR_DPI_TYPE; 0 is MDT_EFFECTIVE_DPI."
	// Both names are Windows SDK identifiers (upper case); a constant family is written with a star: "ABE_*".
	readonly Regex _mirrorComment = new(@"^// Mirrors Win32 [A-Z][A-Z0-9_]*\*?; 0 is [A-Z][A-Z0-9_]*\.$", RegexOptions.Compiled);
	// Any other comment that speaks of mirroring is a mistyped one: it fails instead of being ignored.
	readonly Regex _mirrorAttempt = new(@"\bmirrors?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
	readonly Regex _nativeImport = new(@"\[\s*(?:DllImport|LibraryImport)\b", RegexOptions.Compiled);
	readonly Dictionary<string, string?> _projectFiles = [];
	readonly HashSet<string> _nativeProjects = [];
	// A Razor block sits inside a wrapper: its enum lines count from the line the block starts on.
	readonly Dictionary<SyntaxTree, int> _lineOffsets = [];

	// skippedPaths are folders relative to the root, with forward slashes: "external/Synqra".
	public EnumScanner(string root, params string[] skippedPaths)
	{
		_root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
		_skippedPaths = skippedPaths;
	}

	public IReadOnlyList<ScannedEnum> ScanEnums()
	{
		var files = EnumerateSourceFiles(_root).ToList();
		var sources = files
			.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
			.ToDictionary(path => path, File.ReadAllText)
			;
		_nativeProjects.UnionWith(sources
			.Where(source => _nativeImport.IsMatch(source.Value))
			.Select(source => FindProjectName(Path.GetDirectoryName(source.Key)!))
			);
		var razorTrees = files
			.Where(path => path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
			.SelectMany(ParseRazorCodeBlocks)
			;
		// A second pass defines every #if symbol, so an enum in a block the first pass drops is seen too.
		var conditional = _options.WithPreprocessorSymbols(CollectConditionSymbols(sources.Values));
		return ScanEnums(sources, _options, razorTrees)
			.Concat(ScanEnums(sources, conditional, []))
			.DistinctBy(scanned => (scanned.File, scanned.Line))
			.ToList()
			;
	}

	IEnumerable<ScannedEnum> ScanEnums(Dictionary<string, string> sources, CSharpParseOptions options, IEnumerable<SyntaxTree> extraTrees)
	{
		var trees = sources
			.Select(source => CSharpSyntaxTree.ParseText(source.Value, options, source.Key))
			.Where(tree => !IsGenerated(tree))
			.Concat(extraTrees)
			.ToList()
			;
		// Every tree in one compilation: a member set from another file's constant still resolves.
		var compilation = CSharpCompilation.Create(
			"EnumScan"
			, trees
			, [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]
			);
		return trees
			.SelectMany(tree => DescribeEnums(compilation.GetSemanticModel(tree), tree))
			.ToList()
			;
	}

	IEnumerable<string> CollectConditionSymbols(IEnumerable<string> texts)
		=> texts
			.SelectMany(text => _conditionDirective.Matches(text))
			.SelectMany(match => _identifier.Matches(match.Groups[1].Value))
			.Select(match => match.Value)
			.Where(name => name is not "true" and not "false")
			.Distinct()
			.ToList()
			;

	IEnumerable<string> EnumerateSourceFiles(string folder)
	{
		var subfolders = Directory.EnumerateDirectories(folder)
			.Where(sub => !IsSkipped(sub))
			;
		return Directory.EnumerateFiles(folder)
			.Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
			.Concat(subfolders.SelectMany(EnumerateSourceFiles))
			;
	}

	bool IsSkipped(string folder)
		=> _skippedFolders.Contains(Path.GetFileName(folder), StringComparer.OrdinalIgnoreCase)
			|| _skippedPaths.Contains(Path.GetRelativePath(_root, folder).Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);

	// The project is the nearest .csproj at or above the file's folder.
	string FindProjectName(string folder)
		=> FindProjectFile(folder) is { } project
			? Path.GetFileNameWithoutExtension(project)
			: "(no project)";

	string? FindProjectFile(string folder)
	{
		if (!_projectFiles.TryGetValue(folder, out var project))
		{
			var parent = Path.GetDirectoryName(folder);
			project = Directory.EnumerateFiles(folder, "*.csproj").FirstOrDefault()
				?? (parent is null || string.Equals(folder, _root, StringComparison.OrdinalIgnoreCase)
					? null
					: FindProjectFile(parent));
			_projectFiles[folder] = project;
		}
		return project;
	}

	// Generated code is not ours to fix: *.g.cs, *.Designer.cs and an <auto-generated> header.
	bool IsGenerated(SyntaxTree tree)
	{
		var name = Path.GetFileName(tree.FilePath);
		var head = tree.GetText().ToString(new TextSpan(0, Math.Min(tree.Length, 600)));
		return name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
			|| name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
			|| name.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase)
			|| head.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase);
	}

	// Each @code/@functions block becomes the body of the component's partial class, in the namespace Razor gives it.
	IEnumerable<SyntaxTree> ParseRazorCodeBlocks(string path)
	{
		var text = File.ReadAllText(path);
		var prefix = $"namespace {ResolveRazorNamespace(path, text)} {{ partial class {Path.GetFileNameWithoutExtension(path)} ";
		return _codeBlockStart.Matches(text)
			.Select(match => match.Index + match.Length - 1)
			.Select(start => WrapCodeBlock(path, text, start, prefix))
			.ToList()
			;
	}

	SyntaxTree WrapCodeBlock(string path, string text, int start, string prefix)
	{
		// The C# parser finds where the block's braces close, past strings and comments.
		var probe = CSharpSyntaxTree.ParseText(_probePrefix + text[start..], _options);
		var probeClass = probe.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().First();
		var block = text.Substring(start, Math.Min(probeClass.CloseBraceToken.Span.End - _probePrefix.Length, text.Length - start));
		var tree = CSharpSyntaxTree.ParseText(prefix + block + " }", _options, path);
		_lineOffsets[tree] = text[..start].Count(ch => ch == '\n');
		return tree;
	}

	// Razor's rule: @namespace in the file, else the nearest _Imports.razor @namespace plus the folders below it, else the project's root namespace plus the folders.
	string ResolveRazorNamespace(string path, string text)
	{
		var own = _namespaceDirective.Match(text);
		return own.Success
			? own.Groups[1].Value
			: ResolveFolderNamespace(Path.GetDirectoryName(path)!, []);
	}

	string ResolveFolderNamespace(string folder, List<string> below)
	{
		var imports = Path.Combine(folder, "_Imports.razor");
		var importsNamespace = File.Exists(imports) ? _namespaceDirective.Match(File.ReadAllText(imports)) : Match.Empty;
		var project = Directory.EnumerateFiles(folder, "*.csproj").FirstOrDefault();
		var parent = Path.GetDirectoryName(folder);
		return importsNamespace.Success
			? JoinNamespace(importsNamespace.Groups[1].Value, below)
			: project is not null
				? JoinNamespace(ResolveRootNamespace(project), below)
				: parent is null
					? JoinNamespace("Unknown", below)
					: ResolveFolderNamespace(parent, [Path.GetFileName(folder), .. below]);
	}

	string ResolveRootNamespace(string project)
	{
		var property = _rootNamespaceProperty.Match(File.ReadAllText(project));
		return property.Success ? property.Groups[1].Value : Path.GetFileNameWithoutExtension(project);
	}

	string JoinNamespace(string root, List<string> below)
		=> string.Join('.', [root, .. below]);

	IEnumerable<string> ReadLeadingComments(EnumDeclarationSyntax declaration)
		=> declaration.GetLeadingTrivia()
			.Where(trivia => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
			.Select(trivia => trivia.ToString().Trim())
			;

	string? FindMirrorComment(EnumDeclarationSyntax declaration)
		=> ReadLeadingComments(declaration)
			.FirstOrDefault(comment => _mirrorComment.IsMatch(comment))
			;

	string? FindMalformedMirrorComment(EnumDeclarationSyntax declaration)
		=> ReadLeadingComments(declaration)
			.FirstOrDefault(comment => _mirrorAttempt.IsMatch(comment) && !_mirrorComment.IsMatch(comment))
			;

	IEnumerable<ScannedEnum> DescribeEnums(SemanticModel model, SyntaxTree tree)
		=> tree.GetRoot()
			.DescendantNodes()
			.OfType<EnumDeclarationSyntax>()
			.Select(declaration => DescribeEnum(model, declaration))
			;

	ScannedEnum DescribeEnum(SemanticModel model, EnumDeclarationSyntax declaration)
	{
		var symbol = model.GetDeclaredSymbol(declaration)!;
		var fields = declaration.Members
			.Select(member => model.GetDeclaredSymbol(member))
			.OfType<IFieldSymbol>()
			.ToList()
			;
		var zero = fields.FirstOrDefault(field => field.HasConstantValue && Convert.ToDecimal(field.ConstantValue) == 0m);
		var project = FindProjectName(Path.GetDirectoryName(declaration.SyntaxTree.FilePath)!);
		return new ScannedEnum(
			project
			, symbol.ToDisplayString()
			, Path.GetRelativePath(_root, declaration.SyntaxTree.FilePath).Replace('\\', '/')
			, declaration.GetLocation().GetLineSpan().StartLinePosition.Line + 1 + _lineOffsets.GetValueOrDefault(declaration.SyntaxTree)
			, zero?.Name
			, fields.Any(field => !field.HasConstantValue)
			, FindMirrorComment(declaration)
			, FindMalformedMirrorComment(declaration)
			, _nativeProjects.Contains(project)
			);
	}
}
