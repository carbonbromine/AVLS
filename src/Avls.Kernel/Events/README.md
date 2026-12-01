### 全局脉冲事件
指整个内核的时间模拟推进最基本单位时间触发的事件。比如主系统每一分钟进行一次模拟，那么每一分钟便会通过事件系统发布一次全局脉冲事件
### EventKernelSubsystem
纯组合根容器与顶层门面，提供显式 DI 构造函数与单一真值工厂构造方式，暴露内核的核心管线接口供其它插件调用；世界时间推进已剥离为独立的 `WorldTickDriver`，容器通过 `WorldTicker` 属性对外暴露（调用 `WorldTicker.TickWorldAsync` 即可触发全局脉冲事件）。
![alt text](download.svg)


### 基本运行线路：
对于常规的全局脉冲事件，每次触发都走BlindFactEventBus（事件总线），由总线调度后激活各个订阅者。  
如果插件想要发布常规实现，可以通过后续建成的SDK调用该总线，可以按照tag/topic/topic模糊匹配的方式来发布。如果不希望此次事件激活大模型，wakeupLevel为None，否则进入激活LLM的委托路线