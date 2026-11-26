# 固定入口远端管理

`relay.py` 和 `install.py` 原样来自 [CATunnel macOS 仓库](https://github.com/YusenHou519/CATunnel/tree/4da7a0c121af4cd73704b7b8b71f472c0fd93fec/experimental/fixed_entry)。管理脚本在上传前校验这两份文件的 SHA-256，并复用上游安装器的权限、端口冲突和已有实例保护。

上游文件随附 [MIT 许可证](UPSTREAM-LICENSE.txt)。

通过现有 Windows SSH 别名运行。服务器需要有 Python 3.9 或更高版本，默认命令为 `python3`。若默认 Python 偏旧，可通过 `-PythonPath` 指定已有解释器的绝对路径。Windows 和远端都无需安装额外组件。

```powershell
$entry = @{ SshAlias = 'my-server'; RemotePort = 17892 }
.\Manage-FixedEntry.ps1 -Action Status @entry
.\Manage-FixedEntry.ps1 -Action Install @entry
```

`Status` 返回 `missing`、`stopped` 或 `running`。`Install` 在该用户的 `~/.catunnel/fixed-entry/<端口>/` 内安装上游 relay，并用另一条 SSH 会话确认进程仍在运行，入口也处于空闲状态。入口与后台 SSH 通道在服务器上均使用 IPv4 回环地址。工具遇到被占用的端口、正在使用的入口或未能验证的安装会拒绝处理。

如需回滚到普通反向转发，先断开 Windows 端这个固定入口的连接，再确认状态中的 `active_generation` 为空。现有 SSH 中途断开时，最后一次确认的远端租约最多存活 20 秒。然后用状态查询返回的 `epoch` 停止该入口：

```powershell
$state = .\Manage-FixedEntry.ps1 -Action Status @entry
.\Manage-FixedEntry.ps1 -Action Stop -ExpectedEpoch $state.epoch @entry
```

`Stop` 校验 helper 的文件摘要、进程参数、Unix 控制套接字和 `epoch`，通过 Linux `pidfd` 停止该闲置进程。它保留已安装的脚本和日志供后续检查和重启。如果安装或停止遇到超时，新的 `Status` 查询可以确认远端操作是否已经完成。

## Linux 开机启动

当前 Linux 用户的 `@reboot` 规则运行 `~/.catunnel/fixed-entry-boot/boot_relay.py`。它会验证转接程序的摘要和节点身份。异常关机后，它只清理该节点已记录且失效的控制套接字和就绪文件，再启动转接程序。共享家目录的集群需要在实际承担入口的节点上配置。若 cron 的默认 Python 低于 3.9，请用 `-PythonPath` 指定兼容解释器的绝对路径。

```powershell
$entry = @{ SshAlias = 'my-server'; RemotePort = 17892 }
.\Configure-FixedEntryBoot.ps1 -Action Status @entry
```

首次启用时，先用 `Manage-FixedEntry.ps1 -Action Install` 启动转接程序，再用 `Configure-FixedEntryBoot.ps1 -Action Prepare` 记录当前实例的身份，最后用 `-Action Enable` 写入一条有标记的 `@reboot` 规则。`-Action Disable` 只移除该规则，其他用户任务保持原样。已在运行的入口可按上面的停止流程处理。

Windows 无法直达服务器时，维护脚本可显式传入 `-ProxyJump <SSH别名>`。两个 SSH 层都使用已有的主机公钥校验和非交互认证。这一选项适用于维护连接，不会改 Windows 应用的隧道路线。

