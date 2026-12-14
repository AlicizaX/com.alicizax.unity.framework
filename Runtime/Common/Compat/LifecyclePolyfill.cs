#if !ALICIZAX_LIFECYCLE
namespace Unity.Scripting.LifecycleManagement
{
    /// <summary>
    /// 6.5 以下没有静态状态生命周期特性。这里补一个同名的空特性，业务代码直接标注、不写 <c>#if</c>；
    /// 6.5+ 解析到引擎的 <c>Unity.Scripting</c> 程序集，Unity 7 据此不再报 UAL0010 / UAL0013。
    /// 全框架共用这一份，模块里不要再各放一份，否则同一程序集内会重复定义。
    /// </summary>
    [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct | System.AttributeTargets.Field |
                           System.AttributeTargets.Property | System.AttributeTargets.Event)]
    internal sealed class NoAutoStaticsCleanupAttribute : System.Attribute
    {
    }
}
#endif
