using Ember;

// 显式 Burst 策略：碰撞管线的全部 Job 要求生成 Burst 调度器。
// Unity.Burst 不可用或调度器无法解析时在编译期 / BuildAccess 显式失败，绝不静默回退托管调度。
[assembly: EmberJobCompilation(EmberJobCompilationMode.Burst)]

// 仅供实现与测试访问：预算数学、witness 缓存、BvhBuilder 过滤重载、拒绝帧冻结 Job
// 等实现细节不进入公开 API；测试程序集经此可见（与 Ember.Navigation 同一先例）。
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Ember.Collision.Tests")]
