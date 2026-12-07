# AI Sandboxes on AKS with OpenSandbox and Kata Containers

An AI agent that writes code also needs somewhere to run it. That is where
sandboxing becomes interesting: give the agent an execution environment without
giving it your workstation.

For this demo, I installed **OpenSandbox on Azure Kubernetes Service (AKS) with
Kata Containers**, using
[weinong/opensandbox-aks](https://github.com/weinong/opensandbox-aks).

Credit belongs where it belongs:
[Weinong Wang](https://github.com/weinong) is the author of the AKS deployment
framework used here. **My contribution was simply installing OpenSandbox on AKS
clusters with Kata Containers and recording this demo.** I did not build the
framework. The upstream
[OpenSandbox project](https://github.com/opensandbox-group/OpenSandbox) provides
the sandbox platform.

## Watch the demo

The recording is about three minutes: a look at OpenSandbox's architecture,
the Python client, and the sandbox workloads in Kubernetes.

<video controls playsinline preload="metadata"
  aria-label="AI sandboxes on AKS with OpenSandbox and Kata Containers, demonstrated by Alex Bilyk"
  style="width: 100%; height: auto;">
  <source src="./ai-sandboxes-aks.mp4" type="video/mp4">
  Your browser does not support embedded video.
  <a href="./ai-sandboxes-aks.mp4">Watch or download the demo.</a>
</video>

[Open the video directly.](./ai-sandboxes-aks.mp4)

## Why AKS?

The interesting part is the separation of responsibilities:

- **OpenSandbox** provides APIs for creating sandboxes and executing commands.
- **Kata Containers** gives each sandboxed pod a lightweight VM with its own
  guest kernel, rather than sharing the host kernel as ordinary containers do.
- **AKS** supplies the managed Kubernetes platform: scheduling, node pools,
  and familiar workload-management tools.

That is the platform story I want to highlight. AI execution environments do not
have to become a separate infrastructure island. An open-source sandbox framework
can run on AKS while using VM-backed pod isolation.

Isolation is not a substitute for production hardening. Authentication, network
access, secrets, resource limits, and cleanup still need deliberate configuration.
[AKS Pod Sandboxing](https://learn.microsoft.com/en-us/azure/aks/use-pod-sandboxing)
also has node and VM requirements; check those before choosing your environment.

Want to try it? Start with
[Weinong's repository](https://github.com/weinong/opensandbox-aks).
The framework is his work. This demo shows AKS as the platform underneath it.
