using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;

/// <summary>
/// インターフェースを介してオブジェクトを操作するプロキシを動的に生成します。
/// Reflection.Emit を使用し、直接呼び出し（Direct Call）を行う IL を生成することで、
/// 実行時のオーバーヘッドを最小限に抑えています。
/// ※構造体を渡した場合、内部でボックス化によるコピーが発生するため
/// プロキシを介した値の変更が元の変数に反映されませんのでサポート外とします。
/// </summary>
public static class InterfaceProxy
{
    // プロセス全体で共有される動的アセンブリ。
    // Run 指定によりメモリ上でのみ実行し、ディスクへの保存は行いません。
    private static readonly AssemblyBuilder _assembly =
        AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(nameof(InterfaceProxy)), AssemblyBuilderAccess.Run);

    private static readonly ModuleBuilder _module =
        _assembly.DefineDynamicModule("MainModule");

    // 型生成はコストが高いため、一度生成した Proxy 型は
    // インターフェースとターゲット型のペアでキャッシュします。
    private static readonly ConcurrentDictionary<(Type, Type), Type> _proxyTypeCache = new();

    // 生成した Proxy 型のインスタンス化（new）を高速化するため
    // コンストラクタ呼び出しをデリゲートとしてキャッシュします。
    private static readonly ConcurrentDictionary<Type, Func<object, object>> _ctorCache = new();

    /// <summary>
    /// ターゲットオブジェクトを、インターフェース T を実装したプロキシとしてラップします。
    /// </summary>
    /// <typeparam name="T">実装させるインターフェース型</typeparam>
    /// <param name="target">ラップ対象のインスタンス</param>
    /// <returns>T を実装した動的プロキシインスタンス</returns>
    public static T Create<T>(object target)
    {
        var interfaceType = typeof(T);
        if (!interfaceType.IsInterface)
            throw new InvalidOperationException($"{interfaceType.Name} はインターフェースではありません。");

        if (target == null)
            throw new ArgumentNullException(nameof(target));

        // 型キャッシュを確認してプロキシ型を取得
        // 無い場合はプロキシ型を生成してキャッシュに登録
        var targetType = target.GetType();
        if (!_proxyTypeCache.TryGetValue((interfaceType, targetType), out var proxyType))
        {
            // 値型は未サポート
            if (targetType.IsValueType)
                throw new NotSupportedException($"値型 ({targetType.Name}) はサポートされていません。参照型（クラス）のみ指定してください。");

            proxyType = _proxyTypeCache.GetOrAdd((interfaceType, targetType),
                key => BuildType(key.Item1, key.Item2));
        }

        // コンストラクタデリゲートを取得して生成
        var ctor = _ctorCache.GetOrAdd(proxyType, BuildCtor);
        return (T)ctor(target);
    }

    /// <summary>
    /// プロキシ型のコンストラクタ呼び出し式をコンパイルします。
    /// 生成される処理: (object target) => new ProxyType(target)
    /// </summary>
    private static Func<object, object> BuildCtor(Type proxyType)
    {
        var param = Expression.Parameter(typeof(object), "target");
        // 構造上、必ず存在するコンストラクタを「!」で取得
        var ctorInfo = proxyType.GetConstructor(new[] { typeof(object) })!;
        var newExpr = Expression.New(ctorInfo, param);
        return Expression.Lambda<Func<object, object>>(newExpr, param).Compile();
    }

    /// <summary>
    /// TypeBuilder を使用して、実行時に新しいクラス型を構築します。
    /// </summary>
    private static Type BuildType(Type interfaceType, Type targetType)
    {
        var tb = _module.DefineType(
            $"Proxy_{interfaceType.Name}_{targetType.Name}_{Guid.NewGuid():N}",
            TypeAttributes.Public);

        // インターフェースの実装を宣言
        tb.AddInterfaceImplementation(interfaceType);

        // 実際のターゲット（Apple, SuperOven 等）を保持する private フィールドを定義
        var targetField = tb.DefineField("_target", typeof(object), FieldAttributes.Private);

        // --- コンストラクタの定義 ---
        // 実装内容: public Proxy(object target) { this._target = target; }
        var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(object) });
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);                                               // [Stack: this]
        il.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!); // [Stack: (empty)] base() 呼び出し
        il.Emit(OpCodes.Ldarg_0);                                               // [Stack: this]
        il.Emit(OpCodes.Ldarg_1);                                               // [Stack: this, target]
        il.Emit(OpCodes.Stfld, targetField);                                    // [Stack: (empty)] this._target = target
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
            ImplementMethod(tb, method, targetType, targetField);

        return tb.CreateTypeInfo().AsType();
    }

    /// <summary>
    /// 各メソッドの実装 IL を生成し、ターゲットへ転送します。
    /// </summary>
    private static void ImplementMethod(TypeBuilder tb, MethodInfo interfaceMethod, Type targetType, FieldInfo targetField)
    {
        var parameters = interfaceMethod.GetParameters();
        var paramTypes = parameters.Select(p => p.ParameterType).ToArray();

        // 1. プロキシクラス上にメソッドを定義
        var methodBuilder = tb.DefineMethod(
            interfaceMethod.Name,
            MethodAttributes.Public | MethodAttributes.Virtual,
            interfaceMethod.ReturnType,
            paramTypes);

        // 2. ターゲットクラスから一致するメソッドを厳密に検索
        // 名前とジェネリック性が一致し、かつ各引数の型（ByRef含む）が等価なものを抽出
        var targetMethod = targetType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m =>
                m.Name == interfaceMethod.Name &&
                m.IsGenericMethod == interfaceMethod.IsGenericMethod &&
                m.GetParameters().Length == parameters.Length &&
                m.GetParameters().Zip(parameters, (t, i) => new { Target = t, Interface = i })
                    .All(p =>
                    {
                        var tType = p.Target.ParameterType;
                        var iType = p.Interface.ParameterType;

                        // ジェネリック引数（T, T&, T[]など）が含まれる場合
                        // インターフェースのTとクラスのTは「別の型オブジェクト」なので、
                        // 文字列による名前比較(T&等)とByRef属性の比較で同一性を確認します。
                        if (iType.ContainsGenericParameters && tType.ContainsGenericParameters)
                        {
                            return tType.Name == iType.Name && tType.IsByRef == iType.IsByRef;
                        }

                        // 通常の型（string, int等）は型オブジェクトそのものを比較
                        return tType == iType;
                    })
            );

        // 3. ジェネリックメソッドの場合の型パラメータ転送処理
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
            if (targetMethod != null && targetMethod.IsGenericMethod)
                targetMethod = targetMethod.MakeGenericMethod(genericBuilders);
        }

        if (targetMethod == null)
            throw new MissingMethodException(targetType.Name, interfaceMethod.Name);

        // 4. IL 生成：呼び出しの核
        var il = methodBuilder.GetILGenerator();

        // [手順 A] 呼び出し対象（ターゲット）をロード
        il.Emit(OpCodes.Ldarg_0);                // [Stack: this(Proxy)]
        il.Emit(OpCodes.Ldfld, targetField);     // [Stack: this._target(object)]
        il.Emit(OpCodes.Castclass, targetType);  // [Stack: this._target(TargetType)] 型キャスト(不正な場合はInvalidCastException)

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
}
