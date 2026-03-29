using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;

/// <summary>
/// 複数のオブジェクトが同じメソッドを持つ場合の選択戦略を定義します。
/// </summary>
public enum CompositeStrategy
{
    /// <summary> 配列の先頭に近いオブジェクトのメソッドを優先します。 </summary>
    FirstMatch,
    /// <summary> 配列の最後に近いオブジェクトのメソッドを優先します。 </summary>
    LastMatch,
    /// <summary> 複数のオブジェクトが同じメソッドを持つ場合、例外をスローします。 </summary>
    ErrorOnConflict
}

/// <summary>
/// 複数のオブジェクトを合成し、インターフェースを介して操作するプロキシを動的に生成します。
/// Reflection.Emit を使用し、特定のターゲットへ直接転送（Direct Call）を行う IL を生成することで、
/// 実行時のオーバーヘッドを最小限に抑えています。
/// ※構造体を渡した場合、内部でボックス化によるコピーが発生するため
/// プロキシを介した値の変更が元の変数に反映されませんのでサポート外とします。
/// </summary>
public static class CompositeInterfaceProxy
{
    // プロセス全体で共有される動的アセンブリ。
    // Run 指定によりメモリ上でのみ実行し、ディスクへの保存は行いません。
    private static readonly AssemblyBuilder _assembly =
        AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(nameof(CompositeInterfaceProxy)), AssemblyBuilderAccess.Run);

    private static readonly ModuleBuilder _module =
        _assembly.DefineDynamicModule("MainModule");

    // 型生成はコストが高いため、一度生成した Proxy 型はキャッシュ
    // キー: (インターフェース型, ターゲット型の組み合わせ, 戦略)
    private static readonly ConcurrentDictionary<(Type, string, CompositeStrategy), Type> _proxyTypeCache = new();

    // 生成した Proxy 型のインスタンス化（new）を高速化するため
    // コンストラクタ呼び出しをデリゲートとしてキャッシュします。
    private static readonly ConcurrentDictionary<Type, Func<object[], object>> _ctorCache = new();

    /// <summary>
    /// 複数のターゲットオブジェクトを合成し、インターフェース T を実装したプロキシとしてラップします。
    /// </summary>
    /// <typeparam name="T">実装させるインターフェース型</typeparam>
    /// <param name="targets">ラップ対象のインスタンス群</param>
    /// <param name="strategy">メソッド重複時の選択戦略（基本は ErrorOnConflict を推奨）</param>
    /// <returns>T を実装した動的プロキシインスタンス</returns>
    public static T Create<T>(object[] targets, CompositeStrategy strategy = CompositeStrategy.ErrorOnConflict)
    {
        var interfaceType = typeof(T);
        if (!interfaceType.IsInterface)
            throw new InvalidOperationException($"{interfaceType.Name} はインターフェースではありません。");

        if (targets == null || targets.Length == 0)
            throw new ArgumentException("ターゲットオブジェクトを1つ以上指定してください。");

        // null排除
        var validTargets = targets?.Where(t => t != null).ToArray();
        if (validTargets == null || validTargets.Length == 0)
            throw new ArgumentException("有効なターゲットオブジェクトを1つ以上指定してください。");

        // ターゲット型の組み合わせを文字列キー化
        var targetTypes = validTargets.Select(t => t.GetType()).ToArray();
        var typesKey = string.Join("|", targetTypes.Select(t => t.FullName));

        // 型キャッシュを確認してプロキシ型を取得
        // 無い場合はプロキシ型を生成してキャッシュに登録
        if (!_proxyTypeCache.TryGetValue((interfaceType, typesKey, strategy), out var proxyType))
        {
            // 値型は未サポート
            var invalidTypes = targetTypes
                .Where(t => t.IsValueType)
                .Select(t => t.Name)
                .Distinct()
                .ToList();
            if (invalidTypes.Any())
            {
                throw new NotSupportedException(
                    $"値型 ({string.Join(", ", invalidTypes)}) はサポートされていません。参照型（クラス）のみ指定してください。");
            }

            proxyType = _proxyTypeCache.GetOrAdd((interfaceType, typesKey, strategy),
                key => BuildType(interfaceType, targetTypes, strategy));
        }

        // コンストラクタデリゲートを取得して生成
        var ctor = _ctorCache.GetOrAdd(proxyType, BuildCtor);
        return (T)ctor(validTargets);
    }

    /// <summary>
    /// プロキシ型のコンストラクタ呼び出し式をコンパイルします。
    /// 生成される処理: (object[] targets) => new ProxyType(targets)
    /// </summary>
    private static Func<object[], object> BuildCtor(Type proxyType)
    {
        var param = Expression.Parameter(typeof(object[]), "targets");
        // 構造上、必ず存在するコンストラクタを「!」で取得
        var ctorInfo = proxyType.GetConstructor(new[] { typeof(object[]) })!;
        var newExpr = Expression.New(ctorInfo, param);
        return Expression.Lambda<Func<object[], object>>(newExpr, param).Compile();
    }

    /// <summary>
    /// TypeBuilder を使用して、実行時に新しいクラス型を構築します。
    /// </summary>
    private static Type BuildType(Type interfaceType, Type[] targetTypes, CompositeStrategy strategy)
    {
        var tb = _module.DefineType(
            $"CompositeProxy_{interfaceType.Name}_{Guid.NewGuid():N}",
            TypeAttributes.Public);

        tb.AddInterfaceImplementation(interfaceType);

        // ターゲットの配列を保持する private フィールドを定義
        var targetsField = tb.DefineField("_targets", typeof(object[]), FieldAttributes.Private);

        // --- コンストラクタの定義 ---
        // 実装内容: public Proxy(object[] targets) { this._targets = targets; }
        var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(object[]) });
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);                                               // [Stack: this]
        il.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!); // [Stack: (empty)] base() 呼び出し
        il.Emit(OpCodes.Ldarg_0);                                               // [Stack: this]
        il.Emit(OpCodes.Ldarg_1);                                               // [Stack: this, target]
        il.Emit(OpCodes.Stfld, targetsField);                                   // [Stack: (empty)] this._target = target
        il.Emit(OpCodes.Ret);

        // --- メソッドの収集 (継承対応) ---
        // インターフェースが他のインターフェースを継承している場合に対応するため、再帰的に収集
        // プロパティアクセサやイベントアクセサを含む全メソッドを実装
        // Distinct により、複数の継承経路がある場合でも重複実装を防ぐ
        var allMethods = interfaceType.GetInterfaces()
            .Append(interfaceType)
            .SelectMany(i => i.GetMethods())
            .Distinct();

        foreach (var method in allMethods)
        {
            // 全ターゲットの中から、当該メソッドを持つ候補を抽出
            var candidates = targetTypes
                .Select((type, index) => new { type, index, targetMethod = FindMatchingMethod(type, method) })
                .Where(x => x.targetMethod != null)
                .ToList();

            if (candidates.Count == 0)
                throw new MissingMethodException($"{interfaceType.Name}.{method.Name} を実装するオブジェクトがターゲット内に存在しません。");

            // 合成元メソッドが重複していた場合、戦略に基づいて採用するターゲットを1つ決定
            var selected = strategy switch
            {
                CompositeStrategy.FirstMatch => candidates.First(),
                CompositeStrategy.LastMatch => candidates.Last(),
                CompositeStrategy.ErrorOnConflict => candidates.Count > 1 ? throw new AmbiguousMatchException(
                    $"メソッド '{method.Name}' が複数のターゲットで重複しています。({string.Join(", ", candidates.Select(c => c.type.Name))})"
                ) : candidates.First(),

                _ => throw new NotImplementedException($"Strategy '{strategy}' は未実装です。")
            };

            ImplementMethod(tb, method, selected.targetMethod!, selected.type, targetsField, selected.index);
        }

        return tb.CreateTypeInfo().AsType();
    }

    /// <summary>
    /// 各メソッドの実装 IL を生成し、特定のターゲットインデックスへ転送します。
    /// </summary>
    private static void ImplementMethod(TypeBuilder tb, MethodInfo interfaceMethod, MethodInfo targetMethod, Type targetType, FieldInfo targetsField, int targetIndex)
    {
        var parameters = interfaceMethod.GetParameters();
        var paramTypes = parameters.Select(p => p.ParameterType).ToArray();

        // 1. プロキシクラス上にメソッドを定義
        var methodBuilder = tb.DefineMethod(
            interfaceMethod.Name,
            MethodAttributes.Public | MethodAttributes.Virtual,
            interfaceMethod.ReturnType,
            paramTypes);

        // ジェネリックパラメータの転送
        if (interfaceMethod.IsGenericMethod)
        {
            var genericArgs = interfaceMethod.GetGenericArguments();
            var genericBuilders = methodBuilder.DefineGenericParameters(genericArgs.Select(a => a.Name).ToArray());

            for (int i = 0; i < genericArgs.Length; i++)
            {
                // 制約（where T : class, new() 等）をプロキシメソッドにコピー
                genericBuilders[i].SetGenericParameterAttributes(genericArgs[i].GenericParameterAttributes);
                genericBuilders[i].SetBaseTypeConstraint(genericArgs[i].GetGenericParameterConstraints().FirstOrDefault(c => !c.IsInterface));
                genericBuilders[i].SetInterfaceConstraints(genericArgs[i].GetGenericParameterConstraints().Where(c => c.IsInterface).ToArray());
            }

            // ターゲット側のメソッドを、プロキシ側で定義した型引数でバインド
            if (targetMethod.IsGenericMethod)
                targetMethod = targetMethod.MakeGenericMethod(genericBuilders);
        }

        // IL 生成
        var il = methodBuilder.GetILGenerator();

        // [手順 A] ターゲット配列から特定の要素をロードしてキャスト
        il.Emit(OpCodes.Ldarg_0);                // [Stack: this]
        il.Emit(OpCodes.Ldfld, targetsField);    // [Stack: this._targets]
        il.Emit(OpCodes.Ldc_I4, targetIndex);    // [Stack: this._targets, index]
        il.Emit(OpCodes.Ldelem_Ref);             // [Stack: object]
        il.Emit(OpCodes.Castclass, targetType);  // [Stack: TargetType]

        // [手順 B] 引数をスタックに積む
        // ref や out は「アドレス」としてスタックに積まれる
        for (int i = 0; i < paramTypes.Length; i++)
        {
            il.Emit(OpCodes.Ldarg, i + 1);
        }

        // [手順 C] ターゲットメソッドの実行
        il.Emit(targetMethod.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, targetMethod);

        // [手順 D] 戻り値を返却
        il.Emit(OpCodes.Ret);

        // インターフェース実装の紐付け（VTable の正当な構築）
        tb.DefineMethodOverride(methodBuilder, interfaceMethod);
    }

    /// <summary>
    /// ターゲット型からインターフェースメソッドと一致するシグネチャを検索します。
    /// </summary>
    private static MethodInfo? FindMatchingMethod(Type targetType, MethodInfo interfaceMethod)
    {
        var parameters = interfaceMethod.GetParameters();
        return targetType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m =>
                m.Name == interfaceMethod.Name &&
                m.IsGenericMethod == interfaceMethod.IsGenericMethod &&
                m.GetParameters().Length == parameters.Length &&
                m.GetParameters().Zip(parameters, (t, i) => new { T = t.ParameterType, I = i.ParameterType })
                    .All(p => p.T.Name == p.I.Name && p.T.IsByRef == p.I.IsByRef)
            );
    }
}