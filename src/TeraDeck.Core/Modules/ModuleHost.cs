using TeraDeck.Core.Logging;

namespace TeraDeck.Core.Modules;

/// <summary>模块装配器：校验、拓扑排序并依次调用各模块的 <see cref="ITeraDeckModule.Configure"/>。</summary>
public static class ModuleHost
{
    public static ServiceRegistry Build(IReadOnlyList<ITeraDeckModule> modules, ILog? log = null)
    {
        ArgumentNullException.ThrowIfNull(modules);
        log ??= NullLog.Instance;

        IReadOnlyList<ITeraDeckModule> ordered = Order(modules);
        var registry = new ServiceRegistry();

        foreach (ITeraDeckModule module in ordered)
        {
            log.Debug($"Configuring module {module.Id}");
            try
            {
                module.Configure(registry);
            }
            catch (ModuleCompositionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ModuleCompositionException($"模块 {module.Id} 注册失败。", ex);
            }
        }

        registry.Freeze();
        log.Info($"Modules ready: {string.Join(", ", ordered.Select(m => m.Id))}");
        return registry;
    }

    /// <summary>按依赖关系排序（依赖在前）；同时校验重复 id、缺失依赖与循环依赖。</summary>
    public static IReadOnlyList<ITeraDeckModule> Order(IReadOnlyList<ITeraDeckModule> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);

        var byId = new Dictionary<string, ITeraDeckModule>(StringComparer.Ordinal);
        foreach (ITeraDeckModule module in modules)
        {
            if (string.IsNullOrWhiteSpace(module.Id))
                throw new ModuleCompositionException("模块 id 不能为空。");
            if (!byId.TryAdd(module.Id, module))
                throw new ModuleCompositionException($"模块 id 重复：{module.Id}");
        }

        foreach (ITeraDeckModule module in modules)
        {
            foreach (string dep in module.DependsOn)
            {
                if (string.Equals(dep, module.Id, StringComparison.Ordinal))
                    throw new ModuleCompositionException($"模块 {module.Id} 不能依赖自身。");
                if (!byId.ContainsKey(dep))
                    throw new ModuleCompositionException($"模块 {module.Id} 依赖的模块 {dep} 未注册。");
            }
        }

        var result = new List<ITeraDeckModule>(modules.Count);
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 0=未访问 1=访问中 2=完成
        var path = new Stack<string>();

        void Visit(ITeraDeckModule module)
        {
            state.TryGetValue(module.Id, out int s);
            if (s == 2) return;
            if (s == 1)
            {
                string cycle = string.Join(" -> ", path.Reverse().Append(module.Id));
                throw new ModuleCompositionException($"模块依赖存在循环：{cycle}");
            }

            state[module.Id] = 1;
            path.Push(module.Id);
            foreach (string dep in module.DependsOn)
                Visit(byId[dep]);
            path.Pop();
            state[module.Id] = 2;
            result.Add(module);
        }

        foreach (ITeraDeckModule module in modules)
            Visit(module);

        return result;
    }
}
