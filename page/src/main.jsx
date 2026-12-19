import { createRoot } from "react-dom/client";
import "./layers.css";
import "@thekrystalship/krystal/styles.css";
import "@thekrystalship/krystal-chat/styles.css";
import "./site.css";
import { App } from "./App.jsx";

createRoot(document.getElementById("root")).render(<App />);
