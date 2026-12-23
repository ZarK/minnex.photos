import { installNetworkOffGuard } from "./network-helper.ts";

process.env.MINNEX_DISABLE_NETWORK = "1";
installNetworkOffGuard();
