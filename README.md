# 👀 VRCFaceTracking 繁體中文

新增功能如圖+運算改用Rust語言

<img width="1200" height="780" alt="{B148D965-7A28-40BD-902A-047EE9B6F8D5}" src="https://github.com/user-attachments/assets/fee23126-a75c-4ae9-92c4-29af607924c5" />

<img width="951" height="618" alt="{EAFCDB96-0BE9-4A1C-9B18-25045A14EDE6}" src="https://github.com/user-attachments/assets/e8e07095-176a-4bee-911c-6e7bbde35be1" />

<img width="950" height="611" alt="{EC4CF2BD-BBAD-4106-A7B9-7F17F709D262}" src="https://github.com/user-attachments/assets/4ec50d24-271b-4a71-8f1d-7de214c49d26" />

<img width="947" height="620" alt="{49B215E0-9DC1-46A9-86CF-715FD914EE59}" src="https://github.com/user-attachments/assets/8bf7a7e6-d588-41b7-9f16-36fed2225b55" />



Provides eye tracking and lip tracking in VRChat by providing a bridge between your tracking hardware and VRChat's OSC server.
## [Get started here!](https://docs.vrcft.io/docs/intro/getting-started)

[![Discord](https://discord.com/api/guilds/849300336128032789/widget.png)](https://discord.com/invite/vrcft)

## 🎥 Demo

[![](https://i.imgur.com/iQkw12C.jpg)](https://youtu.be/ZTVnh8aaf9U)

## 🛠 Avatar Setup

For this app to work, you'll need to be using an avatar with the correct parameters or an avatar config file with the correct mappings. The system is designed to control your avatar's eyes and lips via simple blend states but what the parameters control is completely up to you.

### [List of Parameters](https://docs.vrcft.io/docs/tutorial-avatars/tutorial-avatars-extras/parameters/)

## 👀 [Eye Parameters](https://docs.vrcft.io/docs/tutorial-avatars/tutorial-avatars-extras/parameters/#eye-tracking-parameters)

### [Eye Tracking Setup Guide](https://github.com/benaclejames/VRCFaceTracking/wiki/Eye-Tracking-Setup)

It's not required to use all of these parameters. In fact, you don't need to use any of them if you intend on using VRChat's built-in eye tracking system. Similar to the setup of parameters with Unity Animation Controllers, these are all case-sensitive and must be copied **EXACTLY** as shown into your Avatar's base parameters. A typical setup might look something like this:<br>
![](https://i.imgur.com/kfJD1Bl.png)

We strongly encourage you to [consult the docs](https://docs.vrcft.io) for a setup guide and more info as to what each parameter does

## :lips: [Lip and Face Parameters](https://docs.vrcft.io/docs/tutorial-avatars/tutorial-avatars-extras/parameters/#expression-tracking-parameters)

There are a large number of parameters you can use for lip and face tracking. 

### [Combined Lip Parameters](https://docs.vrcft.io/docs/tutorial-avatars/tutorial-avatars-extras/parameters/#addtional-simplified-tracking-parameters) - Combined parameters to group mutually exclusive face shapes.

## ⛓ External Modules

Use the module registry to download addons and add support for your hardware!
